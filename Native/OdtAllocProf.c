// OdtAllocProf.c - Native Mono BDWGC allocation profiler for ODT-Telemetry.
//
// Hooks Mono's built-in profiler allocation callback (`mono_profiler_set_gc_allocation_callback`)
// strictly during a time-boxed profiling window, then detaches (`NULL`) so runtime overhead
// returns to 0.00% when idle.
//
// Design invariants:
// - Zero managed allocations inside the hot callback (pure C, no Mono string/object APIs).
// - Zero locks held while calling `mono_stack_walk_no_il` (walk into stack-local array first,
//   then acquire SRWLOCK strictly for the ~40ns open-addressed hash table insert).
// - Per-thread reentrancy guard (`tl_in_cb`) + atomic `g_in_flight` drain on stop so tables
//   are never read or freed while any thread is still inside the callback.
// - 100% exact per-Type and per-Thread byte/count accounting; byte-weighted stack sampling
//   (`sample_stride_bytes` per thread + 100% of allocations >= `large_alloc_bytes`, or 100%
//   every-allocation stacks when `sample_stride_bytes == 0`) with zero small-vs-large bias.

#define WIN32_LEAN_AND_MEAN
#include <windows.h>
#include <stdint.h>
#include <stdlib.h>
#include <string.h>
#include <stdio.h>

#ifdef ODT_ALLOC_TEST
#define ODT_EXPORT
#else
#define ODT_EXPORT __declspec(dllexport)
#endif

#define TYPE_CAP    16384u  // Power of 2; ~12k distinct MonoClass* before overflow
#define THREAD_CAP  512u    // Power of 2
#define STACK_CAP   32768u  // Power of 2; ~24k distinct call stacks before overflow
#define MAX_FRAMES  12u

// --- Mono C API function pointer types (verified against Unity 2022.3.43f1 mono-2.0-bdwgc.dll) ---
typedef void*       (*fn_mono_profiler_create_t)(void *prof);
typedef int32_t     (*fn_mono_profiler_enable_allocations_t)(void);
typedef void        (*fn_mono_profiler_gc_alloc_cb_t)(void *prof, void *obj);
typedef void        (*fn_mono_profiler_set_gc_alloc_cb_t)(void *handle, fn_mono_profiler_gc_alloc_cb_t cb);
typedef void        (*fn_mono_profiler_method_free_cb_t)(void *prof, void *method);
typedef void        (*fn_mono_profiler_set_method_free_cb_t)(void *handle, fn_mono_profiler_method_free_cb_t cb);
typedef void*       (*fn_mono_object_get_class_t)(void *obj);
typedef uint32_t    (*fn_mono_object_get_size_t)(void *obj);
typedef const char* (*fn_mono_class_get_name_t)(void *klass);
typedef const char* (*fn_mono_class_get_namespace_t)(void *klass);
typedef void*       (*fn_mono_class_get_nesting_type_t)(void *klass);
typedef void*       (*fn_mono_class_get_image_t)(void *klass);
typedef const char* (*fn_mono_image_get_name_t)(void *image);
typedef int32_t     (*fn_mono_stack_walk_cb_t)(void *method, int32_t native_offset, int32_t il_offset, int32_t managed, void *user_data);
typedef void        (*fn_mono_stack_walk_no_il_t)(fn_mono_stack_walk_cb_t func, void *user_data);
typedef char*       (*fn_mono_method_full_name_t)(void *method, int32_t signature);
typedef void*       (*fn_mono_method_get_class_t)(void *method);
typedef void        (*fn_mono_free_t)(void *ptr);

typedef struct MonoApi {
    fn_mono_profiler_create_t           profiler_create;
    fn_mono_profiler_enable_allocations_t profiler_enable_allocations;
    fn_mono_profiler_set_gc_alloc_cb_t  profiler_set_gc_alloc_cb;
    fn_mono_profiler_set_method_free_cb_t profiler_set_method_free_cb;
    fn_mono_object_get_class_t          object_get_class;
    fn_mono_object_get_size_t           object_get_size;
    fn_mono_class_get_name_t            class_get_name;
    fn_mono_class_get_namespace_t       class_get_namespace;
    fn_mono_class_get_nesting_type_t    class_get_nesting_type;
    fn_mono_class_get_image_t           class_get_image;
    fn_mono_image_get_name_t            image_get_name;
    fn_mono_stack_walk_no_il_t          stack_walk_no_il;
    fn_mono_method_full_name_t          method_full_name;
    fn_mono_method_get_class_t          method_get_class;
    fn_mono_free_t                      mono_free;
} MonoApi;

typedef struct TypeEntry {
    void     *klass;
    uint64_t  total_bytes;
    uint64_t  count;
    uint64_t  main_bytes;
    uint64_t  main_count;
    uint64_t  bg_bytes;
    uint64_t  bg_count;
    uint32_t  max_bytes;
    uint32_t  min_bytes;
} TypeEntry;

typedef struct ThreadEntry {
    uint32_t  tid;
    uint8_t   used;
    uint8_t   is_main;
    uint64_t  total_bytes;
    uint64_t  count;
} ThreadEntry;

typedef struct StackEntry {
    void     *klass;
    uint8_t   used;
    uint8_t   is_main;
    uint8_t   depth;
    uint8_t   _pad;
    uint32_t  last_tid;
    uint32_t  max_bytes;
    uint64_t  hash;
    uint64_t  est_bytes;
    uint64_t  raw_bytes;
    uint64_t  samples;
    void     *frames[MAX_FRAMES];
} StackEntry;

typedef struct WalkCtx {
    void    *frames[MAX_FRAMES];
    uint8_t  depth;
} WalkCtx;

// --- Global state ---
static MonoApi      g_api;
static int          g_api_ready = 0;
static int          g_method_free_registered = 0;
static void        *g_prof_handle = NULL;
static SRWLOCK      g_api_lock = SRWLOCK_INIT;
static SRWLOCK      g_lock = SRWLOCK_INIT;
static volatile LONG g_active = 0;
static volatile LONG g_in_flight = 0;
static volatile LONG g_run_gen = 0;
static volatile LONG g_has_stacks = 0;

static uint32_t     g_main_tid = 0;
static uint32_t     g_sample_stride = 4096u;
static uint32_t     g_large_alloc = 1024u;
static int32_t      g_capture_stacks = 1;
static int64_t      g_qpc_freq = 10000000;
static int64_t      g_start_qpc = 0;
static volatile LONGLONG g_stop_qpc = 0;
static int64_t      g_deadline_qpc = 0;

static TypeEntry   *g_types = NULL;
static uint32_t     g_types_used = 0;
static uint64_t     g_types_overflow_bytes = 0;
static uint64_t     g_types_overflow_count = 0;

static ThreadEntry *g_threads = NULL;
static uint32_t     g_threads_used = 0;
static uint64_t     g_threads_overflow_bytes = 0;

static StackEntry  *g_stacks = NULL;
static uint32_t     g_stacks_used = 0;
static uint64_t     g_stacks_overflow_bytes = 0;
static uint64_t     g_stacks_overflow_samples = 0;

static uint64_t     g_total_bytes = 0;
static uint64_t     g_total_count = 0;
static uint64_t     g_main_bytes = 0;
static uint64_t     g_main_count = 0;
static uint64_t     g_bg_bytes = 0;
static uint64_t     g_bg_count = 0;
static uint64_t     g_stack_walks = 0;

static DWORD        g_tls_in_cb = TLS_OUT_OF_INDEXES;
static DWORD        g_tls_accum = TLS_OUT_OF_INDEXES;

static int ensure_tls(void) {
    if (g_tls_in_cb == TLS_OUT_OF_INDEXES) {
        DWORD idx = TlsAlloc();
        if (idx == TLS_OUT_OF_INDEXES) return 0;
        g_tls_in_cb = idx;
    }
    if (g_tls_accum == TLS_OUT_OF_INDEXES) {
        DWORD idx = TlsAlloc();
        if (idx == TLS_OUT_OF_INDEXES) return 0;
        g_tls_accum = idx;
    }
    return 1;
}

static inline int64_t qpc_now(void) {
    LARGE_INTEGER li;
    QueryPerformanceCounter(&li);
    return li.QuadPart;
}

static inline uint64_t mix64(uint64_t x) {
    x ^= x >> 33;
    x *= 0xff51afd7ed558ccdULL;
    x ^= x >> 33;
    x *= 0xc4ceb9fe1a85ec53ULL;
    x ^= x >> 33;
    return x;
}

static int32_t stack_walk_cb(void *method, int32_t native_offset, int32_t il_offset, int32_t managed, void *user_data) {
    (void)native_offset;
    (void)il_offset;
    WalkCtx *ctx = (WalkCtx *)user_data;
    if (!method || !managed) return 0;
    if (ctx->depth < MAX_FRAMES) {
        ctx->frames[ctx->depth++] = method;
    }
    return (ctx->depth >= MAX_FRAMES) ? 1 : 0;
}

static void record_type_locked(void *klass, uint32_t sz, uint8_t is_main) {
    uint32_t mask = TYPE_CAP - 1u;
    uint32_t idx = (uint32_t)(mix64((uintptr_t)klass) & mask);
    for (uint32_t probe = 0; probe < TYPE_CAP; ++probe) {
        TypeEntry *e = &g_types[idx];
        if (e->klass == klass) {
            e->total_bytes += sz;
            e->count += 1;
            if (is_main) { e->main_bytes += sz; e->main_count += 1; }
            else         { e->bg_bytes += sz;   e->bg_count += 1; }
            if (sz > e->max_bytes) e->max_bytes = sz;
            if (sz < e->min_bytes) e->min_bytes = sz;
            return;
        }
        if (e->klass == NULL) {
            if (g_types_used >= (TYPE_CAP * 3u) / 4u) {
                g_types_overflow_bytes += sz;
                g_types_overflow_count += 1;
                return;
            }
            e->klass = klass;
            e->total_bytes = sz;
            e->count = 1;
            e->main_bytes = is_main ? sz : 0;
            e->main_count = is_main ? 1 : 0;
            e->bg_bytes = is_main ? 0 : sz;
            e->bg_count = is_main ? 0 : 1;
            e->max_bytes = sz;
            e->min_bytes = sz;
            g_types_used += 1;
            return;
        }
        idx = (idx + 1u) & mask;
    }
    g_types_overflow_bytes += sz;
    g_types_overflow_count += 1;
}

static void record_thread_locked(uint32_t tid, uint32_t sz, uint8_t is_main) {
    uint32_t mask = THREAD_CAP - 1u;
    uint32_t idx = (uint32_t)(mix64((uint64_t)tid) & mask);
    for (uint32_t probe = 0; probe < THREAD_CAP; ++probe) {
        ThreadEntry *e = &g_threads[idx];
        if (e->used && e->tid == tid) {
            e->total_bytes += sz;
            e->count += 1;
            return;
        }
        if (!e->used) {
            if (g_threads_used >= (THREAD_CAP * 3u) / 4u) {
                g_threads_overflow_bytes += sz;
                return;
            }
            e->used = 1;
            e->tid = tid;
            e->is_main = is_main;
            e->total_bytes = sz;
            e->count = 1;
            g_threads_used += 1;
            return;
        }
        idx = (idx + 1u) & mask;
    }
    g_threads_overflow_bytes += sz;
}

static void record_stack_locked(void *klass, uint8_t is_main, uint32_t tid, const WalkCtx *w, uint64_t est_bytes, uint32_t raw_sz) {
    uint64_t h = mix64((uintptr_t)klass ^ ((uint64_t)is_main << 63) ^ ((uint64_t)w->depth << 56));
    for (uint8_t i = 0; i < w->depth; ++i) {
        h = mix64(h ^ (uintptr_t)w->frames[i]);
    }
    if (h == 0) h = 1;

    uint32_t mask = STACK_CAP - 1u;
    uint32_t idx = (uint32_t)(h & mask);
    for (uint32_t probe = 0; probe < STACK_CAP; ++probe) {
        StackEntry *e = &g_stacks[idx];
        if (e->used) {
            if (e->hash == h && e->klass == klass && e->is_main == is_main && e->depth == w->depth) {
                int eq = 1;
                for (uint8_t i = 0; i < w->depth; ++i) {
                    if (e->frames[i] != w->frames[i]) { eq = 0; break; }
                }
                if (eq) {
                    e->est_bytes += est_bytes;
                    e->raw_bytes += raw_sz;
                    e->samples += 1;
                    e->last_tid = tid;
                    if (raw_sz > e->max_bytes) e->max_bytes = raw_sz;
                    return;
                }
            }
        } else {
            if (g_stacks_used >= (STACK_CAP * 3u) / 4u) {
                g_stacks_overflow_bytes += est_bytes;
                g_stacks_overflow_samples += 1;
                return;
            }
            e->used = 1;
            e->klass = klass;
            e->is_main = is_main;
            e->depth = w->depth;
            e->last_tid = tid;
            e->max_bytes = raw_sz;
            e->hash = h;
            e->est_bytes = est_bytes;
            e->raw_bytes = raw_sz;
            e->samples = 1;
            for (uint8_t i = 0; i < w->depth; ++i) e->frames[i] = w->frames[i];
            g_stacks_used += 1;
            if (g_stacks_used == 1u) {
                InterlockedExchange(&g_has_stacks, 1);
            }
            return;
        }
        idx = (idx + 1u) & mask;
    }
    g_stacks_overflow_bytes += est_bytes;
    g_stacks_overflow_samples += 1;
}

static void on_method_free(void *prof, void *method) {
    (void)prof;
    if (!method) return;
    if (InterlockedCompareExchange(&g_has_stacks, 0, 0) == 0) return;

    DWORD saved_gle = GetLastError();
    AcquireSRWLockExclusive(&g_lock);
    if (g_stacks && g_stacks_used > 0u) {
        for (uint32_t i = 0; i < STACK_CAP; ++i) {
            StackEntry *e = &g_stacks[i];
            if (!e->used) continue;
            for (uint8_t f = 0; f < e->depth && f < MAX_FRAMES; ++f) {
                if (e->frames[f] == method) {
                    e->frames[f] = NULL;
                }
            }
        }
    }
    ReleaseSRWLockExclusive(&g_lock);
    if (saved_gle != 0) SetLastError(saved_gle);
}

static void on_gc_allocation(void *prof, void *obj) {
    (void)prof;
    if (!obj) return;
    if (InterlockedCompareExchange(&g_active, 0, 0) == 0) return;
    if (g_tls_in_cb == TLS_OUT_OF_INDEXES) return;

    DWORD saved_gle = GetLastError();
    if (TlsGetValue(g_tls_in_cb) != NULL) {
        if (saved_gle != 0) SetLastError(saved_gle);
        return;
    }

    InterlockedIncrement(&g_in_flight);
    if (InterlockedCompareExchange(&g_active, 0, 0) == 0) {
        InterlockedDecrement(&g_in_flight);
        if (saved_gle != 0) SetLastError(saved_gle);
        return;
    }

    TlsSetValue(g_tls_in_cb, (LPVOID)(uintptr_t)1);

    void *klass = g_api.object_get_class(obj);
    if (klass) {
        uint32_t sz = g_api.object_get_size(obj);
        if (sz == 0) sz = 16u; // defensive floor
        uint32_t tid = (uint32_t)GetCurrentThreadId();
        uint8_t is_main = (tid == g_main_tid) ? 1u : 0u;

        // Decide whether to capture a managed call stack (OUTSIDE g_lock!).
        int do_walk = 0;
        uint64_t est_bytes = 0;
        if (g_capture_stacks) {
            if (g_sample_stride == 0) {
                do_walk = 1;
                est_bytes = sz;
            } else if (sz >= g_large_alloc || sz >= g_sample_stride) {
                do_walk = 1;
                est_bytes = sz;
            } else {
                uint32_t cur_gen = (uint32_t)g_run_gen;
                uint64_t packed = (uint64_t)(uintptr_t)TlsGetValue(g_tls_accum);
                uint32_t prev_gen = (uint32_t)(packed >> 32);
                uint32_t accum = (prev_gen == cur_gen) ? (uint32_t)(packed & 0xFFFFFFFFu) : 0u;
                uint64_t next_accum = (uint64_t)accum + (uint64_t)sz;
                if (next_accum >= (uint64_t)g_sample_stride) {
                    do_walk = 1;
                    est_bytes = next_accum;
                    next_accum = 0;
                }
                uint64_t new_packed = (((uint64_t)cur_gen) << 32) | (uint32_t)(next_accum & 0xFFFFFFFFu);
                TlsSetValue(g_tls_accum, (LPVOID)(uintptr_t)new_packed);
            }
        }

        WalkCtx walk;
        walk.depth = 0;
        if (do_walk) {
            // Hard wall-clock deadline safety fuse (checked on sampled walks).
            if (g_deadline_qpc > 0) {
                int64_t now = qpc_now();
                if (now >= g_deadline_qpc) {
                    InterlockedCompareExchange64(&g_stop_qpc, (LONGLONG)now, 0);
                    InterlockedExchange(&g_active, 0);
                    TlsSetValue(g_tls_in_cb, NULL);
                    InterlockedDecrement(&g_in_flight);
                    if (saved_gle != 0) SetLastError(saved_gle);
                    return;
                }
            }
            if (g_api.stack_walk_no_il) {
                g_api.stack_walk_no_il(stack_walk_cb, &walk);
            }
        }

        AcquireSRWLockExclusive(&g_lock);
        g_total_bytes += sz;
        g_total_count += 1;
        uint64_t count_snap = g_total_count;
        if (is_main) { g_main_bytes += sz; g_main_count += 1; }
        else         { g_bg_bytes += sz;   g_bg_count += 1; }
        record_type_locked(klass, sz, is_main);
        record_thread_locked(tid, sz, is_main);
        if (do_walk) {
            g_stack_walks += 1;
            record_stack_locked(klass, is_main, tid, &walk, est_bytes, sz);
        }
        ReleaseSRWLockExclusive(&g_lock);

        // Periodic deadline fuse check even when g_capture_stacks == 0 (every 2048 allocs).
        if (!do_walk && (count_snap & 2047ULL) == 0ULL && g_deadline_qpc > 0) {
            int64_t now = qpc_now();
            if (now >= g_deadline_qpc) {
                InterlockedCompareExchange64(&g_stop_qpc, (LONGLONG)now, 0);
                InterlockedExchange(&g_active, 0);
            }
        }
    }

    TlsSetValue(g_tls_in_cb, NULL);
    InterlockedDecrement(&g_in_flight);
    if (saved_gle != 0) SetLastError(saved_gle);
}

#ifdef ODT_ALLOC_TEST
void OdtAlloc_TestSetApi(const MonoApi *api) {
    AcquireSRWLockExclusive(&g_api_lock);
    g_api = *api;
    g_api_ready = 1;
    if (!g_prof_handle && g_api.profiler_create) {
        g_prof_handle = g_api.profiler_create(NULL);
    }
    if (g_api.profiler_set_method_free_cb && g_prof_handle) {
        g_api.profiler_set_method_free_cb(g_prof_handle, on_method_free);
        g_method_free_registered = 1;
    } else {
        g_method_free_registered = 0;
    }
    ReleaseSRWLockExclusive(&g_api_lock);
}
void OdtAlloc_TestFireAlloc(void *obj) {
    on_gc_allocation(NULL, obj);
}
void OdtAlloc_TestFireMethodFree(void *method) {
    on_method_free(NULL, method);
}
#endif

static int resolve_mono_api(void) {
    if (g_api_ready) return 1;
    HMODULE mod = GetModuleHandleA("mono-2.0-bdwgc.dll");
    if (!mod) return 0;

    #define LOAD_FN(field, name) \
        g_api.field = (fn_##field##_t)(void*)GetProcAddress(mod, name); \
        if (!g_api.field) return 0;

    g_api.profiler_create            = (fn_mono_profiler_create_t)(void*)GetProcAddress(mod, "mono_profiler_create");
    g_api.profiler_enable_allocations= (fn_mono_profiler_enable_allocations_t)(void*)GetProcAddress(mod, "mono_profiler_enable_allocations");
    g_api.profiler_set_gc_alloc_cb   = (fn_mono_profiler_set_gc_alloc_cb_t)(void*)GetProcAddress(mod, "mono_profiler_set_gc_allocation_callback");
    g_api.profiler_set_method_free_cb= (fn_mono_profiler_set_method_free_cb_t)(void*)GetProcAddress(mod, "mono_profiler_set_method_free_callback");
    g_api.object_get_class           = (fn_mono_object_get_class_t)(void*)GetProcAddress(mod, "mono_object_get_class");
    g_api.object_get_size            = (fn_mono_object_get_size_t)(void*)GetProcAddress(mod, "mono_object_get_size");
    g_api.class_get_name             = (fn_mono_class_get_name_t)(void*)GetProcAddress(mod, "mono_class_get_name");
    g_api.class_get_namespace        = (fn_mono_class_get_namespace_t)(void*)GetProcAddress(mod, "mono_class_get_namespace");
    g_api.class_get_nesting_type     = (fn_mono_class_get_nesting_type_t)(void*)GetProcAddress(mod, "mono_class_get_nesting_type");
    g_api.class_get_image            = (fn_mono_class_get_image_t)(void*)GetProcAddress(mod, "mono_class_get_image");
    g_api.image_get_name             = (fn_mono_image_get_name_t)(void*)GetProcAddress(mod, "mono_image_get_name");
    g_api.stack_walk_no_il           = (fn_mono_stack_walk_no_il_t)(void*)GetProcAddress(mod, "mono_stack_walk_no_il");
    g_api.method_full_name           = (fn_mono_method_full_name_t)(void*)GetProcAddress(mod, "mono_method_full_name");
    g_api.method_get_class           = (fn_mono_method_get_class_t)(void*)GetProcAddress(mod, "mono_method_get_class");
    g_api.mono_free                  = (fn_mono_free_t)(void*)GetProcAddress(mod, "mono_free");
    #undef LOAD_FN

    if (!g_api.profiler_create || !g_api.profiler_enable_allocations || !g_api.profiler_set_gc_alloc_cb ||
        !g_api.object_get_class || !g_api.object_get_size || !g_api.class_get_name ||
        !g_api.class_get_namespace || !g_api.class_get_image || !g_api.image_get_name ||
        !g_api.stack_walk_no_il || !g_api.method_full_name || !g_api.method_get_class || !g_api.mono_free) {
        return 0;
    }

    LARGE_INTEGER freq;
    if (QueryPerformanceFrequency(&freq) && freq.QuadPart > 0) g_qpc_freq = freq.QuadPart;

    g_prof_handle = g_api.profiler_create(NULL);
    if (!g_prof_handle) return 0;
    g_api.profiler_enable_allocations();
    if (g_api.profiler_set_method_free_cb) {
        g_api.profiler_set_method_free_cb(g_prof_handle, on_method_free);
        g_method_free_registered = 1;
    }
    g_api_ready = 1;
    return 1;
}

static int ensure_tables(void) {
    if (!ensure_tls()) return 0;
    if (!g_types)   g_types   = (TypeEntry *)calloc(TYPE_CAP, sizeof(TypeEntry));
    if (!g_threads) g_threads = (ThreadEntry *)calloc(THREAD_CAP, sizeof(ThreadEntry));
    if (!g_stacks)  g_stacks  = (StackEntry *)calloc(STACK_CAP, sizeof(StackEntry));
    return (g_types && g_threads && g_stacks) ? 1 : 0;
}

ODT_EXPORT int32_t OdtAlloc_Init(void) {
    AcquireSRWLockExclusive(&g_api_lock);
    int32_t rc = 0;
    if (!resolve_mono_api()) rc = -1;
    else if (!ensure_tables()) rc = -2;
    ReleaseSRWLockExclusive(&g_api_lock);
    return rc;
}

ODT_EXPORT int32_t OdtAlloc_Start(uint32_t main_tid, uint32_t duration_ms, uint32_t sample_stride_bytes, uint32_t large_alloc_bytes, int32_t capture_stacks) {
    AcquireSRWLockExclusive(&g_api_lock);
    if (InterlockedCompareExchange(&g_active, 0, 0) != 0) {
        ReleaseSRWLockExclusive(&g_api_lock);
        return -3; // already running
    }
    if (!resolve_mono_api()) {
        ReleaseSRWLockExclusive(&g_api_lock);
        return -1;
    }
    if (!ensure_tables()) {
        ReleaseSRWLockExclusive(&g_api_lock);
        return -2;
    }

    // Wait for any residual in-flight callback from a prior run to drain.
    for (int i = 0; i < 2000 && InterlockedCompareExchange(&g_in_flight, 0, 0) != 0; ++i) {
        Sleep(1);
    }
    if (InterlockedCompareExchange(&g_in_flight, 0, 0) != 0) {
        ReleaseSRWLockExclusive(&g_api_lock);
        return -4;
    }

    if (g_api.profiler_set_method_free_cb && g_prof_handle && !g_method_free_registered) {
        g_api.profiler_set_method_free_cb(g_prof_handle, on_method_free);
        g_method_free_registered = 1;
    }

    AcquireSRWLockExclusive(&g_lock);
    memset(g_types, 0, TYPE_CAP * sizeof(TypeEntry));
    memset(g_threads, 0, THREAD_CAP * sizeof(ThreadEntry));
    memset(g_stacks, 0, STACK_CAP * sizeof(StackEntry));
    g_types_used = 0;
    g_types_overflow_bytes = 0;
    g_types_overflow_count = 0;
    g_threads_used = 0;
    g_threads_overflow_bytes = 0;
    g_stacks_used = 0;
    InterlockedExchange(&g_has_stacks, 0);
    g_stacks_overflow_bytes = 0;
    g_stacks_overflow_samples = 0;
    g_total_bytes = 0;
    g_total_count = 0;
    g_main_bytes = 0;
    g_main_count = 0;
    g_bg_bytes = 0;
    g_bg_count = 0;
    g_stack_walks = 0;

    g_main_tid = main_tid ? main_tid : (uint32_t)GetCurrentThreadId();
    g_sample_stride = sample_stride_bytes;
    g_large_alloc = large_alloc_bytes ? large_alloc_bytes : 1024u;
    g_capture_stacks = capture_stacks ? 1 : 0;
    InterlockedIncrement(&g_run_gen);

    g_start_qpc = qpc_now();
    InterlockedExchange64(&g_stop_qpc, 0);
    // Add 1500ms slack to native deadline so C# Update() performs clean stop normally,
    // while still bounding the hook if the main thread stalls.
    uint64_t fuse_ms = (uint64_t)duration_ms + 1500ULL;
    g_deadline_qpc = g_start_qpc + (int64_t)((fuse_ms * (uint64_t)g_qpc_freq) / 1000ULL);
    ReleaseSRWLockExclusive(&g_lock);

    InterlockedExchange(&g_active, 1);
    if (g_api.profiler_set_gc_alloc_cb && g_prof_handle) {
        g_api.profiler_set_gc_alloc_cb(g_prof_handle, on_gc_allocation);
    }
    ReleaseSRWLockExclusive(&g_api_lock);
    return 0;
}

ODT_EXPORT int32_t OdtAlloc_Stop(void) {
    AcquireSRWLockExclusive(&g_api_lock);
    InterlockedExchange(&g_active, 0);
    if (g_api.profiler_set_gc_alloc_cb && g_prof_handle) {
        g_api.profiler_set_gc_alloc_cb(g_prof_handle, NULL);
    }
    InterlockedCompareExchange64(&g_stop_qpc, (LONGLONG)qpc_now(), 0);
    // Drain all in-flight callbacks before callers read tables.
    for (int i = 0; i < 2000 && InterlockedCompareExchange(&g_in_flight, 0, 0) != 0; ++i) {
        Sleep(1);
    }
    int32_t rc = (InterlockedCompareExchange(&g_in_flight, 0, 0) == 0) ? 0 : -1;
    ReleaseSRWLockExclusive(&g_api_lock);
    return rc;
}

ODT_EXPORT int32_t OdtAlloc_IsActive(void) {
    return (int32_t)InterlockedCompareExchange(&g_active, 0, 0);
}

// --- Post-detach JSON formatting helpers (runs ONLY after OdtAlloc_Stop has drained) ---

typedef struct StrBuf {
    char  *data;
    size_t len;
    size_t cap;
    int    oom;
} StrBuf;

static void sb_init(StrBuf *sb, size_t initial_cap) {
    sb->data = (char *)malloc(initial_cap);
    sb->len = 0;
    sb->cap = sb->data ? initial_cap : 0;
    sb->oom = sb->data ? 0 : 1;
    if (sb->data) sb->data[0] = '\0';
}

static void sb_reserve(StrBuf *sb, size_t add) {
    if (sb->oom) return;
    if (sb->len + add + 1 <= sb->cap) return;
    size_t ncap = sb->cap ? sb->cap * 2 : 65536;
    while (ncap < sb->len + add + 1) ncap *= 2;
    char *nd = (char *)realloc(sb->data, ncap);
    if (!nd) { sb->oom = 1; return; }
    sb->data = nd;
    sb->cap = ncap;
}

static void sb_puts(StrBuf *sb, const char *s) {
    if (!s || sb->oom) return;
    size_t n = strlen(s);
    sb_reserve(sb, n);
    if (sb->oom) return;
    memcpy(sb->data + sb->len, s, n);
    sb->len += n;
    sb->data[sb->len] = '\0';
}

static void sb_printf(StrBuf *sb, const char *fmt, ...) {
    if (sb->oom) return;
    char tmp[512];
    va_list ap;
    va_start(ap, fmt);
    int n = vsnprintf(tmp, sizeof(tmp), fmt, ap);
    va_end(ap);
    if (n <= 0) return;
    if ((size_t)n < sizeof(tmp)) {
        sb_reserve(sb, (size_t)n);
        if (!sb->oom) {
            memcpy(sb->data + sb->len, tmp, (size_t)n);
            sb->len += (size_t)n;
            sb->data[sb->len] = '\0';
        }
    } else {
        sb_reserve(sb, (size_t)n);
        if (!sb->oom) {
            va_start(ap, fmt);
            vsnprintf(sb->data + sb->len, (size_t)n + 1, fmt, ap);
            va_end(ap);
            sb->len += (size_t)n;
        }
    }
}

static void sb_json_str(StrBuf *sb, const char *s) {
    sb_puts(sb, "\"");
    if (s) {
        for (const unsigned char *p = (const unsigned char *)s; *p; ++p) {
            unsigned char c = *p;
            if (c == '\"') sb_puts(sb, "\\\"");
            else if (c == '\\') sb_puts(sb, "\\\\");
            else if (c == '\b') sb_puts(sb, "\\b");
            else if (c == '\f') sb_puts(sb, "\\f");
            else if (c == '\n') sb_puts(sb, "\\n");
            else if (c == '\r') sb_puts(sb, "\\r");
            else if (c == '\t') sb_puts(sb, "\\t");
            else if (c < 0x20) sb_printf(sb, "\\u%04x", (unsigned int)c);
            else {
                sb_reserve(sb, 1);
                if (!sb->oom) {
                    sb->data[sb->len++] = (char)c;
                    sb->data[sb->len] = '\0';
                }
            }
        }
    }
    sb_puts(sb, "\"");
}

static void format_class_name_depth(void *klass, char *out, size_t out_sz, int depth) {
    if (!klass) { snprintf(out, out_sz, "<null>"); return; }
    const char *name = g_api.class_get_name ? g_api.class_get_name(klass) : NULL;
    const char *ns = g_api.class_get_namespace ? g_api.class_get_namespace(klass) : NULL;
    void *nesting = (depth < 8 && g_api.class_get_nesting_type) ? g_api.class_get_nesting_type(klass) : NULL;
    if (nesting) {
        char parent[256];
        format_class_name_depth(nesting, parent, sizeof(parent), depth + 1);
        snprintf(out, out_sz, "%s+%s", parent, name ? name : "?");
    } else if (ns && ns[0] != '\0') {
        snprintf(out, out_sz, "%s.%s", ns, name ? name : "?");
    } else {
        snprintf(out, out_sz, "%s", name ? name : "?");
    }
}

static void format_class_name(void *klass, char *out, size_t out_sz) {
    format_class_name_depth(klass, out, out_sz, 0);
}

static const char *get_class_assembly(void *klass) {
    if (!klass || !g_api.class_get_image || !g_api.image_get_name) return "?";
    void *img = g_api.class_get_image(klass);
    if (!img) return "?";
    const char *nm = g_api.image_get_name(img);
    return nm ? nm : "?";
}

static int is_framework_assembly(const char *asm_name) {
    if (!asm_name || asm_name[0] == '\0' || asm_name[0] == '?') return 1;
    if (strcmp(asm_name, "mscorlib") == 0) return 1;
    if (strcmp(asm_name, "netstandard") == 0) return 1;
    if (strcmp(asm_name, "System") == 0) return 1;
    if (strncmp(asm_name, "System.", 7) == 0) return 1;
    if (strncmp(asm_name, "Mono.", 5) == 0) return 1;
    if (strncmp(asm_name, "Microsoft.", 10) == 0) return 1;
    if (strncmp(asm_name, "UnityEngine", 11) == 0) return 1;
    if (strcmp(asm_name, "Newtonsoft.Json") == 0) return 1;
    if (strcmp(asm_name, "0Harmony") == 0) return 1;
    return 0;
}

static int cmp_type_desc(const void *a, const void *b) {
    const TypeEntry *ta = *(const TypeEntry *const *)a;
    const TypeEntry *tb = *(const TypeEntry *const *)b;
    if (tb->total_bytes > ta->total_bytes) return 1;
    if (tb->total_bytes < ta->total_bytes) return -1;
    return 0;
}

static int cmp_thread_desc(const void *a, const void *b) {
    const ThreadEntry *ta = *(const ThreadEntry *const *)a;
    const ThreadEntry *tb = *(const ThreadEntry *const *)b;
    if (tb->total_bytes > ta->total_bytes) return 1;
    if (tb->total_bytes < ta->total_bytes) return -1;
    return 0;
}

static int cmp_stack_desc(const void *a, const void *b) {
    const StackEntry *sa = *(const StackEntry *const *)a;
    const StackEntry *sb = *(const StackEntry *const *)b;
    if (sb->est_bytes > sa->est_bytes) return 1;
    if (sb->est_bytes < sa->est_bytes) return -1;
    return 0;
}

typedef struct OwnerRollup {
    char     assembly[128];
    uint64_t est_bytes;
    uint64_t main_est_bytes;
    uint64_t bg_est_bytes;
    uint64_t samples;
} OwnerRollup;

static int cmp_owner_desc(const void *a, const void *b) {
    const OwnerRollup *oa = (const OwnerRollup *)a;
    const OwnerRollup *ob = (const OwnerRollup *)b;
    if (ob->est_bytes > oa->est_bytes) return 1;
    if (ob->est_bytes < oa->est_bytes) return -1;
    return 0;
}

static const char *find_stack_owner(const StackEntry *s, void **out_owner_method) {
    *out_owner_method = NULL;
    const char *fallback_asm = "<native / no managed frame>";
    for (uint8_t i = 0; i < s->depth; ++i) {
        void *m = s->frames[i];
        if (!m || !g_api.method_get_class) continue;
        void *mc = g_api.method_get_class(m);
        const char *asm_nm = get_class_assembly(mc);
        if (!*out_owner_method && asm_nm && asm_nm[0] != '\0') {
            fallback_asm = asm_nm;
            *out_owner_method = m;
        }
        if (!is_framework_assembly(asm_nm)) {
            *out_owner_method = m;
            return asm_nm;
        }
    }
    return fallback_asm;
}

// Writes UTF-8 JSON report into a newly malloc'd string returned in *out_json.
// Caller MUST release it with OdtAlloc_FreeString(*out_json).
ODT_EXPORT int32_t OdtAlloc_BuildReportJson(uint32_t top_types, uint32_t top_stacks, char **out_json) {
    if (!out_json) return -1;
    *out_json = NULL;

    AcquireSRWLockExclusive(&g_api_lock);
    if (InterlockedCompareExchange(&g_active, 0, 0) != 0) {
        ReleaseSRWLockExclusive(&g_api_lock);
        return -2; // must stop first
    }
    if (InterlockedCompareExchange(&g_in_flight, 0, 0) != 0) {
        ReleaseSRWLockExclusive(&g_api_lock);
        return -5; // callbacks still in flight
    }
    if (!g_types || !g_threads || !g_stacks) {
        ReleaseSRWLockExclusive(&g_api_lock);
        return -3;
    }

    if (top_types == 0) top_types = 40;
    if (top_stacks == 0) top_stacks = 50;

    AcquireSRWLockShared(&g_lock);

    int64_t stop_qpc = (int64_t)InterlockedCompareExchange64(&g_stop_qpc, 0, 0);
    double elapsed_s = (stop_qpc > g_start_qpc && g_qpc_freq > 0)
        ? (double)(stop_qpc - g_start_qpc) / (double)g_qpc_freq
        : 0.0;
    double safe_elapsed = elapsed_s > 0.001 ? elapsed_s : 0.001;
    double total_mb = (double)g_total_bytes / (1024.0 * 1024.0);
    double mb_per_s = total_mb / safe_elapsed;

    // Collect & sort types
    const TypeEntry **type_list = (const TypeEntry **)malloc(TYPE_CAP * sizeof(TypeEntry *));
    uint32_t n_types = 0;
    if (type_list) {
        for (uint32_t i = 0; i < TYPE_CAP; ++i) {
            if (g_types[i].klass != NULL) type_list[n_types++] = &g_types[i];
        }
        qsort(type_list, n_types, sizeof(TypeEntry *), cmp_type_desc);
    }

    // Collect & sort threads
    const ThreadEntry **thread_list = (const ThreadEntry **)malloc(THREAD_CAP * sizeof(ThreadEntry *));
    uint32_t n_threads = 0;
    if (thread_list) {
        for (uint32_t i = 0; i < THREAD_CAP; ++i) {
            if (g_threads[i].used) thread_list[n_threads++] = &g_threads[i];
        }
        qsort(thread_list, n_threads, sizeof(ThreadEntry *), cmp_thread_desc);
    }

    // Collect & sort stacks + compute owner-assembly rollup across ALL recorded stacks
    const StackEntry **stack_list = (const StackEntry **)malloc(STACK_CAP * sizeof(StackEntry *));
    uint32_t n_stacks = 0;
    OwnerRollup owners[256];
    uint32_t named_owners = 0;
    int has_other_owner = 0;
    uint32_t n_owners = 0;
    uint64_t total_stack_est = 0;

    if (stack_list) {
        for (uint32_t i = 0; i < STACK_CAP; ++i) {
            if (!g_stacks[i].used) continue;
            stack_list[n_stacks++] = &g_stacks[i];
            total_stack_est += g_stacks[i].est_bytes;

            void *om = NULL;
            const char *owner = find_stack_owner(&g_stacks[i], &om);
            uint32_t found = named_owners;
            for (uint32_t k = 0; k < named_owners; ++k) {
                if (strcmp(owners[k].assembly, owner) == 0) { found = k; break; }
            }
            if (found == named_owners) {
                if (named_owners < 255u) {
                    snprintf(owners[named_owners].assembly, sizeof(owners[named_owners].assembly), "%s", owner);
                    owners[named_owners].est_bytes = 0;
                    owners[named_owners].main_est_bytes = 0;
                    owners[named_owners].bg_est_bytes = 0;
                    owners[named_owners].samples = 0;
                    found = named_owners++;
                } else {
                    if (!has_other_owner) {
                        snprintf(owners[255].assembly, sizeof(owners[255].assembly), "%s", "<other>");
                        owners[255].est_bytes = 0;
                        owners[255].main_est_bytes = 0;
                        owners[255].bg_est_bytes = 0;
                        owners[255].samples = 0;
                        has_other_owner = 1;
                    }
                    found = 255u;
                }
            }
            owners[found].est_bytes += g_stacks[i].est_bytes;
            if (g_stacks[i].is_main) owners[found].main_est_bytes += g_stacks[i].est_bytes;
            else                     owners[found].bg_est_bytes += g_stacks[i].est_bytes;
            owners[found].samples += g_stacks[i].samples;
        }
        n_owners = has_other_owner ? 256u : named_owners;
        qsort(stack_list, n_stacks, sizeof(StackEntry *), cmp_stack_desc);
        qsort(owners, n_owners, sizeof(OwnerRollup), cmp_owner_desc);
    }

    StrBuf sb;
    sb_init(&sb, 131072);

    sb_printf(&sb,
        "{\"elapsed_sec\":%.4f,\"main_tid\":%u,\"sample_stride_bytes\":%u,\"large_alloc_bytes\":%u,"
        "\"capture_stacks\":%s,\"total_bytes\":%llu,\"total_mb\":%.3f,\"mb_per_s\":%.3f,"
        "\"total_count\":%llu,\"count_per_s\":%.1f,"
        "\"main_bytes\":%llu,\"main_mb_per_s\":%.3f,\"main_count\":%llu,"
        "\"bg_bytes\":%llu,\"bg_mb_per_s\":%.3f,\"bg_count\":%llu,"
        "\"stack_walks\":%llu,\"stack_est_bytes\":%llu,"
        "\"unique_types\":%u,\"unique_threads\":%u,\"unique_stacks\":%u,"
        "\"types_overflow_bytes\":%llu,\"stacks_overflow_bytes\":%llu,",
        elapsed_s, g_main_tid, g_sample_stride, g_large_alloc,
        g_capture_stacks ? "true" : "false",
        (unsigned long long)g_total_bytes, total_mb, mb_per_s,
        (unsigned long long)g_total_count, (double)g_total_count / safe_elapsed,
        (unsigned long long)g_main_bytes, ((double)g_main_bytes / (1024.0 * 1024.0)) / safe_elapsed, (unsigned long long)g_main_count,
        (unsigned long long)g_bg_bytes,   ((double)g_bg_bytes   / (1024.0 * 1024.0)) / safe_elapsed, (unsigned long long)g_bg_count,
        (unsigned long long)g_stack_walks, (unsigned long long)total_stack_est,
        n_types, n_threads, n_stacks,
        (unsigned long long)g_types_overflow_bytes, (unsigned long long)g_stacks_overflow_bytes);

    // Owner assemblies
    sb_puts(&sb, "\"by_owner_assembly\":[");
    double stack_denom = total_stack_est > 0 ? (double)total_stack_est : 1.0;
    for (uint32_t i = 0; i < n_owners && i < 40; ++i) {
        if (i > 0) sb_puts(&sb, ",");
        double omb = (double)owners[i].est_bytes / (1024.0 * 1024.0);
        sb_puts(&sb, "{\"assembly\":");
        sb_json_str(&sb, owners[i].assembly);
        sb_printf(&sb, ",\"est_bytes\":%llu,\"est_mb_per_s\":%.3f,\"main_mb_per_s\":%.3f,\"bg_mb_per_s\":%.3f,\"pct\":%.2f,\"samples\":%llu}",
            (unsigned long long)owners[i].est_bytes,
            omb / safe_elapsed,
            ((double)owners[i].main_est_bytes / (1024.0 * 1024.0)) / safe_elapsed,
            ((double)owners[i].bg_est_bytes   / (1024.0 * 1024.0)) / safe_elapsed,
            100.0 * (double)owners[i].est_bytes / stack_denom,
            (unsigned long long)owners[i].samples);
    }
    sb_puts(&sb, "],");

    // Threads
    sb_puts(&sb, "\"by_thread\":[");
    double tot_denom = g_total_bytes > 0 ? (double)g_total_bytes : 1.0;
    for (uint32_t i = 0; i < n_threads && i < 30; ++i) {
        if (i > 0) sb_puts(&sb, ",");
        const ThreadEntry *t = thread_list[i];
        sb_printf(&sb, "{\"tid\":%u,\"is_main\":%s,\"bytes\":%llu,\"mb_per_s\":%.3f,\"count\":%llu,\"pct\":%.2f}",
            t->tid, t->is_main ? "true" : "false",
            (unsigned long long)t->total_bytes,
            ((double)t->total_bytes / (1024.0 * 1024.0)) / safe_elapsed,
            (unsigned long long)t->count,
            100.0 * (double)t->total_bytes / tot_denom);
    }
    sb_puts(&sb, "],");

    // Top Types (100% exact)
    sb_puts(&sb, "\"top_types\":[");
    for (uint32_t i = 0; i < n_types && i < top_types; ++i) {
        if (i > 0) sb_puts(&sb, ",");
        const TypeEntry *t = type_list[i];
        char cname[384];
        format_class_name(t->klass, cname, sizeof(cname));
        const char *asm_nm = get_class_assembly(t->klass);
        double avg_b = t->count > 0 ? (double)t->total_bytes / (double)t->count : 0.0;
        sb_puts(&sb, "{\"type\":");
        sb_json_str(&sb, cname);
        sb_puts(&sb, ",\"assembly\":");
        sb_json_str(&sb, asm_nm);
        sb_printf(&sb, ",\"bytes\":%llu,\"mb_per_s\":%.3f,\"pct\":%.2f,\"count\":%llu,\"count_per_s\":%.1f,"
                       "\"avg_bytes\":%.1f,\"max_bytes\":%u,\"main_mb_per_s\":%.3f,\"bg_mb_per_s\":%.3f}",
            (unsigned long long)t->total_bytes,
            ((double)t->total_bytes / (1024.0 * 1024.0)) / safe_elapsed,
            100.0 * (double)t->total_bytes / tot_denom,
            (unsigned long long)t->count,
            (double)t->count / safe_elapsed,
            avg_b, t->max_bytes,
            ((double)t->main_bytes / (1024.0 * 1024.0)) / safe_elapsed,
            ((double)t->bg_bytes   / (1024.0 * 1024.0)) / safe_elapsed);
    }
    sb_puts(&sb, "],");

    // Top Call Stacks (byte-weighted)
    sb_puts(&sb, "\"top_stacks\":[");
    for (uint32_t i = 0; i < n_stacks && i < top_stacks; ++i) {
        if (i > 0) sb_puts(&sb, ",");
        const StackEntry *s = stack_list[i];
        char cname[384];
        format_class_name(s->klass, cname, sizeof(cname));
        void *owner_method = NULL;
        const char *owner_asm = find_stack_owner(s, &owner_method);
        char *owner_mname = (owner_method && g_api.method_full_name) ? g_api.method_full_name(owner_method, 0) : NULL;

        sb_puts(&sb, "{\"type\":");
        sb_json_str(&sb, cname);
        sb_puts(&sb, ",\"owner_assembly\":");
        sb_json_str(&sb, owner_asm);
        sb_puts(&sb, ",\"owner_method\":");
        sb_json_str(&sb, owner_mname ? owner_mname : "<native>");
        if (owner_mname && g_api.mono_free) g_api.mono_free(owner_mname);

        sb_printf(&sb, ",\"is_main\":%s,\"last_tid\":%u,\"est_bytes\":%llu,\"est_mb_per_s\":%.3f,\"pct\":%.2f,\"samples\":%llu,\"max_bytes\":%u,\"frames\":[",
            s->is_main ? "true" : "false",
            s->last_tid,
            (unsigned long long)s->est_bytes,
            ((double)s->est_bytes / (1024.0 * 1024.0)) / safe_elapsed,
            100.0 * (double)s->est_bytes / stack_denom,
            (unsigned long long)s->samples,
            s->max_bytes);

        for (uint8_t f = 0; f < s->depth; ++f) {
            if (f > 0) sb_puts(&sb, ",");
            if (!s->frames[f]) {
                sb_json_str(&sb, "<freed-dynamic-method>");
                continue;
            }
            char *mn = g_api.method_full_name ? g_api.method_full_name(s->frames[f], 0) : NULL;
            const char *fasm = g_api.method_get_class ? get_class_assembly(g_api.method_get_class(s->frames[f])) : "?";
            char frame_buf[512];
            snprintf(frame_buf, sizeof(frame_buf), "[%s] %s", fasm, mn ? mn : "?");
            sb_json_str(&sb, frame_buf);
            if (mn && g_api.mono_free) g_api.mono_free(mn);
        }
        sb_puts(&sb, "]}");
    }
    sb_puts(&sb, "]}");

    ReleaseSRWLockShared(&g_lock);

    free(type_list);
    free(thread_list);
    free(stack_list);

    ReleaseSRWLockExclusive(&g_api_lock);

    if (sb.oom) {
        free(sb.data);
        return -4;
    }
    *out_json = sb.data;
    return 0;
}

ODT_EXPORT void OdtAlloc_FreeString(char *ptr) {
    free(ptr);
}
