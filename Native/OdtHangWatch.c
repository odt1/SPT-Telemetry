// OdtHangWatch.c - Native deadlock-safe freeze & hitch watchdog DLL for ODT-Telemetry.
//
// Monitors a game main thread heartbeat from an isolated raw Win32 thread (never attached to
// Mono) and captures offline-unwound x64 call stacks on light hitches, sustained freezes,
// and unrecovered hangs, plus DXGI IDXGIAdapter3 local/non-local VRAM telemetry.
//
// Critical deadlock-safety invariants:
// - The watchdog thread is a raw Win32 CreateThread worker, never registered with Mono.
// - Inside SuspendThread(hThread) .. ResumeThread(hThread):
//   * ZERO heap allocations (malloc/realloc/free).
//   * ZERO CRT locks or stdio calls.
//   * ZERO Win32 loader-lock APIs (GetModuleHandleEx, RtlLookupFunctionEntry,
//     GetModuleFileName, SymFromAddr, VirtualQuery, LoadLibrary).
//   * ZERO user-mode mutexes/SRWLOCKs.
//   * Strictly: SuspendThread -> GetThreadContext(CONTEXT_CONTROL | CONTEXT_INTEGER) ->
//     ReadProcessMemory stack slice [Rsp .. Rsp + 32768] (with 4 KB page-chunk fallback) ->
//     ResumeThread IMMEDIATELY.
// - All x64 UNWIND_INFO / RBP-chain unwinding, module resolution, stack aggregation, and
//   unrecovered JSON file output happen strictly AFTER ResumeThread, with zero malloc in
//   the polling loop or unrecovered dump path.

#define WIN32_LEAN_AND_MEAN
#include <windows.h>
#include <tlhelp32.h>
#include <stdint.h>
#include <stdlib.h>
#include <string.h>
#include <stdio.h>
#include <stdarg.h>
#include <math.h>

#ifdef ODT_HANG_TEST
#define ODT_EXPORT
#else
#define ODT_EXPORT __declspec(dllexport)
#endif

// --- Capacity & tuning constants ---
#define STACK_COPY_BYTES     32768u
#define MAX_STACK_DEPTH      32u
#define MAX_UNIQUE_STACKS    64u
#define MAX_SECONDARY_THRDS  12u
#define MAX_JOB_WORKERS      4u
#define MAX_WATCHED_THREADS  (1u + MAX_SECONDARY_THRDS)
#define EVENT_RING_CAP       64u
#define MOD_CACHE_CAP        512u
#define ROLE_BUF_LEN         48u
#define MOD_NAME_LEN         96u
#define DUMP_PATH_LEN        512u
#define CAPTURES_DIR_LEN     384u

// --- x64 UNWIND_INFO definitions (Microsoft x64 ABI) ---
#define ODT_UWOP_PUSH_NONVOL      0u
#define ODT_UWOP_ALLOC_LARGE      1u
#define ODT_UWOP_ALLOC_SMALL      2u
#define ODT_UWOP_SET_FPREG        3u
#define ODT_UWOP_SAVE_NONVOL      4u
#define ODT_UWOP_SAVE_NONVOL_FAR  5u
#define ODT_UWOP_EPILOG           6u
#define ODT_UWOP_SPARE_CODE       7u
#define ODT_UWOP_SAVE_XMM128      8u
#define ODT_UWOP_SAVE_XMM128_FAR  9u
#define ODT_UWOP_PUSH_MACHFRAME   10u

#define ODT_UNW_FLAG_CHAININFO    0x4u

#define ODT_REG_RAX  0u
#define ODT_REG_RCX  1u
#define ODT_REG_RDX  2u
#define ODT_REG_RBX  3u
#define ODT_REG_RSP  4u
#define ODT_REG_RBP  5u
#define ODT_REG_RSI  6u
#define ODT_REG_RDI  7u
#define ODT_REG_R8   8u
#define ODT_REG_R9   9u
#define ODT_REG_R10  10u
#define ODT_REG_R11  11u
#define ODT_REG_R12  12u
#define ODT_REG_R13  13u
#define ODT_REG_R14  14u
#define ODT_REG_R15  15u

typedef struct OdtUnwindCode {
    uint8_t code_offset;
    uint8_t op_and_info; // low 4 bits = UnwindOp, high 4 bits = OpInfo
} OdtUnwindCode;

typedef struct OdtUnwindInfoHeader {
    uint8_t version_and_flags; // low 3 bits = Version, high 5 bits = Flags
    uint8_t size_of_prolog;
    uint8_t count_of_codes;
    uint8_t frame_reg_and_off; // low 4 bits = FrameRegister, high 4 bits = FrameOffset
} OdtUnwindInfoHeader;

// --- Data model (preallocated, zero malloc in watchdog loop) ---
typedef struct ModEntry {
    uint64_t      base;
    uint64_t      end;
    volatile LONG used_bit;
    char          basename[MOD_NAME_LEN];
} ModEntry;

typedef struct UnwoundStack {
    uint8_t  depth;
    uint32_t jit_mask;
    uint64_t ips[MAX_STACK_DEPTH];
    int16_t  mod_idx[MAX_STACK_DEPTH];
} UnwoundStack;

typedef struct UniqueStack {
    uint32_t count;
    uint8_t  depth;
    uint8_t  _pad[3];
    uint32_t jit_mask;
    uint32_t _pad2;
    uint64_t hash;
    uint64_t ips[MAX_STACK_DEPTH];
    int16_t  mod_idx[MAX_STACK_DEPTH];
} UniqueStack;

typedef struct ThreadSamples {
    uint32_t    tid;
    uint32_t    sample_count;
    uint32_t    unique_count;
    char        role[ROLE_BUF_LEN];
    UniqueStack stacks[MAX_UNIQUE_STACKS];
} ThreadSamples;

typedef enum EventKind {
    EVENT_KIND_HITCH   = 1,
    EVENT_KIND_FREEZE  = 2,
    EVENT_KIND_LOW_FPS = 3
} EventKind;

typedef struct HangEvent {
    EventKind     kind;
    double        duration_ms;
    int32_t       frame;
    uint64_t      start_qpc;
    uint64_t      end_qpc;
    uint64_t      qpc_freq;
    uint8_t       recovered;
    uint32_t      sample_count;
    uint32_t      thread_count;
    uint8_t       in_raid;
    uint8_t       is_loading;
    char          screen_type[64];
    char          context[32];
    char          unrecovered_dump_path[DUMP_PATH_LEN];
    ThreadSamples threads[MAX_WATCHED_THREADS];
} HangEvent;

typedef struct RegisteredThread {
    uint32_t tid;
    char     role[ROLE_BUF_LEN];
} RegisteredThread;

typedef struct WatchedThread {
    uint32_t tid;
    HANDLE   handle;
    uint8_t  owns_handle;
    char     role[ROLE_BUF_LEN];
} WatchedThread;

// --- Optional Win32 API dynamic pointer ---
typedef HRESULT (WINAPI *fn_GetThreadDescription_t)(HANDLE hThread, PWSTR *ppszThreadDescription);

// --- Global state ---
static SRWLOCK      g_api_lock      = SRWLOCK_INIT;
static SRWLOCK      g_ring_lock     = SRWLOCK_INIT;
static SRWLOCK      g_cfg_lock      = SRWLOCK_INIT;
static SRWLOCK      g_mod_lock      = SRWLOCK_INIT;

static volatile LONG     g_running         = 0;
static volatile LONG     g_in_stall        = 0;
static volatile LONG     g_hb_frame        = 0;
static volatile LONG     g_hb_suppress     = 0;
static volatile LONGLONG g_hb_qpc          = 0;
static volatile LONGLONG g_hb_seq          = 0;
static volatile LONGLONG g_resume_qpc      = 0;

static volatile LONGLONG g_total_hitches     = 0;
static volatile LONGLONG g_total_freezes     = 0;
static volatile LONGLONG g_total_bursts      = 0;
static volatile LONGLONG g_total_samples     = 0;
static volatile LONGLONG g_suspend_us_max    = 0;
static volatile LONGLONG g_unrecovered_dumps = 0;
static volatile LONGLONG g_dropped_events    = 0;
static volatile LONG     g_watched_threads   = 0;

static volatile LONG     g_low_fps_ms          = 50;
static volatile LONG     g_low_fps_sustain_ms  = 3000;
static volatile LONG     g_low_fps_cooldown_s  = 30;
static volatile LONG     g_low_fps_samples     = 16;
static volatile LONG     g_low_fps_interval_ms = 40;
static volatile LONG     g_low_fps_armed       = 1;
// Packed atomic burst request: bits [0..1] = kind (1=auto, 2=manual),
// bits [8..15] = samples (4..48), bits [16..23] = interval_ms (20..200).
static volatile LONG     g_burst_req           = 0;
static volatile LONG     g_in_burst            = 0;
static volatile LONG     g_ctx_in_raid         = 0;
static volatile LONG     g_ctx_is_loading      = 0;
static char              g_ctx_screen[64];

static inline LONG pack_burst_req(uint32_t kind, uint32_t samples, uint32_t interval_ms) {
    if (samples < 4u) samples = 4u;
    if (samples > 48u) samples = 48u;
    if (interval_ms < 20u) interval_ms = 20u;
    if (interval_ms > 200u) interval_ms = 200u;
    return (LONG)((kind & 0x3u) | ((samples & 0xFFu) << 8) | ((interval_ms & 0xFFu) << 16));
}

// Main-thread-only low-FPS streak state (touched exclusively in OdtHang_Heartbeat & OdtHang_Start).
static int64_t  g_hb_prev_qpc    = 0;
static int64_t  g_slow_since_qpc = 0;
static uint32_t g_slow_frames    = 0;
static uint32_t g_fast_frames    = 0;
static int64_t  g_last_burst_qpc = 0;

static int64_t  g_qpc_freq        = 10000000;
static uint32_t g_main_tid        = 0;
static uint32_t g_watchdog_tid    = 0;
static uint32_t g_hitch_ms        = 250u;
static uint32_t g_freeze_ms       = 2000u;
static uint32_t g_poll_ms         = 50u;
static uint32_t g_unrecovered_sec = 15u;
static char     g_captures_dir[CAPTURES_DIR_LEN];

static HANDLE   g_main_handle     = NULL;
static HANDLE   g_stop_event      = NULL;
static HANDLE   g_watchdog_thread = NULL;

static fn_GetThreadDescription_t g_pGetThreadDescription = NULL;
static int                       g_thr_desc_checked      = 0;

static RegisteredThread g_reg_threads[MAX_SECONDARY_THRDS];
static uint32_t         g_reg_thread_count = 0;

static ModEntry g_mods[MOD_CACHE_CAP];
static uint32_t g_mod_count = 0;
static uint32_t g_mod_evict_next = 0;

static HangEvent *g_cur_event  = NULL;
static HangEvent *g_ring       = NULL;
static uint32_t   g_ring_head  = 0;
static uint32_t   g_ring_tail  = 0;
static volatile LONG g_ring_count = 0;

// --- Utility helpers ---
static void ensure_qpc_freq(void) {
    LARGE_INTEGER freq;
    if (QueryPerformanceFrequency(&freq) && freq.QuadPart > 0) {
        g_qpc_freq = freq.QuadPart;
    }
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

static void atomic_max_i64(volatile LONGLONG *target, int64_t val) {
    for (;;) {
        LONGLONG cur = InterlockedCompareExchange64(target, 0, 0);
        if (val <= cur) return;
        if (InterlockedCompareExchange64(target, (LONGLONG)val, cur) == cur) return;
    }
}

static void copy_cstr(char *dst, size_t dst_cap, const char *src) {
    if (!dst || dst_cap == 0) return;
    if (!src) {
        dst[0] = '\0';
        return;
    }
    size_t n = strlen(src);
    if (n >= dst_cap) n = dst_cap - 1u;
    memcpy(dst, src, n);
    dst[n] = '\0';
}

static void stamp_event_gameplay_context(HangEvent *ev) {
    if (!ev) return;
    int in_r = InterlockedCompareExchange(&g_ctx_in_raid, 0, 0) != 0 ? 1 : 0;
    int is_l = InterlockedCompareExchange(&g_ctx_is_loading, 0, 0) != 0 ? 1 : 0;
    ev->in_raid = (uint8_t)in_r;
    ev->is_loading = (uint8_t)is_l;
    AcquireSRWLockShared(&g_cfg_lock);
    copy_cstr(ev->screen_type, sizeof(ev->screen_type), g_ctx_screen);
    ReleaseSRWLockShared(&g_cfg_lock);
    const char *ctx = is_l ? (in_r ? "raid_loading" : "menu_transition")
                    : (in_r ? "raid" : "menu");
    copy_cstr(ev->context, sizeof(ev->context), ctx);
}

static int ensure_buffers(void) {
    if (!g_cur_event) {
        g_cur_event = (HangEvent *)calloc(1u, sizeof(HangEvent));
    }
    if (!g_ring) {
        g_ring = (HangEvent *)calloc(EVENT_RING_CAP, sizeof(HangEvent));
    }
    return (g_cur_event && g_ring) ? 1 : 0;
}

static void resolve_thread_desc_api(void) {
    if (g_thr_desc_checked) return;
    g_thr_desc_checked = 1;
    HMODULE hK32 = GetModuleHandleW(L"kernel32.dll");
    if (hK32) {
        g_pGetThreadDescription =
            (fn_GetThreadDescription_t)(void *)GetProcAddress(hK32, "GetThreadDescription");
    }
}

// --- Safe memory & stack helpers ---
static inline int is_canonical_user_addr(uint64_t addr) {
    return (addr >= 0x10000ULL && addr <= 0x00007FFFFFFFFFFFULL) ? 1 : 0;
}

static inline int read_stack_u64(
    const uint8_t *buf,
    uint64_t base_rsp,
    size_t len,
    uint64_t addr,
    uint64_t *out)
{
    if (addr < base_rsp) return 0;
    uint64_t off = addr - base_rsp;
    if (off > (uint64_t)len || (uint64_t)len - off < 8ULL) return 0;
    memcpy(out, buf + (size_t)off, 8u);
    return 1;
}

static int safe_read_proc_mem(uint64_t addr, void *dst, size_t len) {
    if (!is_canonical_user_addr(addr) || len == 0) return 0;
    SIZE_T nread = 0;
    if (!ReadProcessMemory(GetCurrentProcess(), (LPCVOID)(uintptr_t)addr, dst, len, &nread)) {
        return 0;
    }
    return (nread == (SIZE_T)len) ? 1 : 0;
}

// --- CRITICAL SECTION: SuspendThread .. ResumeThread ---
// Zero heap allocations, zero CRT calls, zero locks, zero loader-lock APIs.
static int capture_thread_snapshot(
    HANDLE hThread,
    CONTEXT *out_ctx,
    uint8_t *stack_buf,
    size_t stack_buf_cap,
    uint64_t *out_stack_rsp,
    size_t *out_stack_len)
{
    HANDLE hSelf = GetCurrentProcess();
    memset(out_ctx, 0, sizeof(*out_ctx));
    out_ctx->ContextFlags = CONTEXT_CONTROL | CONTEXT_INTEGER;

    int64_t t0 = qpc_now();
    DWORD prev = SuspendThread(hThread);
    if (prev == (DWORD)-1) {
        return 0;
    }

    BOOL ctx_ok = GetThreadContext(hThread, out_ctx);
    uint64_t rsp = 0;
    size_t copied = 0;

    if (ctx_ok && out_ctx->Rsp >= 0x10000ULL && out_ctx->Rsp <= 0x00007FFFFFFFFFFFULL) {
        rsp = out_ctx->Rsp;
        SIZE_T nread = 0;
        if (ReadProcessMemory(hSelf, (LPCVOID)(uintptr_t)rsp, stack_buf, stack_buf_cap, &nread) &&
            nread > 0) {
            copied = (size_t)nread;
        } else {
            size_t off = 0;
            while (off < stack_buf_cap) {
                uint64_t addr = rsp + (uint64_t)off;
                size_t page_rem = 4096u - (size_t)(addr & 4095ULL);
                size_t to_read = stack_buf_cap - off;
                if (to_read > page_rem) to_read = page_rem;
                SIZE_T nr = 0;
                if (!ReadProcessMemory(
                        hSelf,
                        (LPCVOID)(uintptr_t)addr,
                        stack_buf + off,
                        to_read,
                        &nr)) {
                    if (nr > 0 && nr <= to_read) {
                        off += (size_t)nr;
                    }
                    break;
                }
                off += (size_t)nr;
                if (nr < to_read) break;
            }
            copied = off;
        }
    }

    ResumeThread(hThread);
    int64_t t1 = qpc_now();

    if (t1 > t0 && g_qpc_freq > 0) {
        int64_t us = ((t1 - t0) * 1000000LL) / g_qpc_freq;
        if (us < 1) us = 1;
        atomic_max_i64(&g_suspend_us_max, us);
    }

    if (!ctx_ok) return 0;
    *out_stack_rsp = rsp;
    *out_stack_len = copied;
    return 1;
}

// --- Module resolution cache (strictly OUTSIDE SuspendThread) ---
static int16_t resolve_module_for_ip(uint64_t lookup_ip, uint64_t actual_ip) {
    if (!is_canonical_user_addr(lookup_ip)) return -1;

    AcquireSRWLockShared(&g_mod_lock);
    for (uint32_t i = 0; i < g_mod_count; ++i) {
        if (lookup_ip >= g_mods[i].base && lookup_ip < g_mods[i].end) {
            if (g_mods[i].used_bit == 0) {
                InterlockedExchange(&g_mods[i].used_bit, 1);
            }
            int16_t res = (actual_ip >= g_mods[i].base) ? (int16_t)i : -1;
            ReleaseSRWLockShared(&g_mod_lock);
            return res;
        }
    }
    ReleaseSRWLockShared(&g_mod_lock);

    MEMORY_BASIC_INFORMATION mbi;
    memset(&mbi, 0, sizeof(mbi));
    if (VirtualQuery((LPCVOID)(uintptr_t)lookup_ip, &mbi, sizeof(mbi)) == 0) {
        return -1;
    }
    if (mbi.Type != MEM_IMAGE || mbi.AllocationBase == NULL) {
        return -1;
    }

    uint64_t mod_base = (uint64_t)(uintptr_t)mbi.AllocationBase;
    uint64_t mod_end  = (uint64_t)(uintptr_t)mbi.BaseAddress + (uint64_t)mbi.RegionSize;

    // Read PE SizeOfImage safely so one cache entry covers the entire DLL.
    IMAGE_DOS_HEADER dos;
    if (safe_read_proc_mem(mod_base, &dos, sizeof(dos)) &&
        dos.e_magic == IMAGE_DOS_SIGNATURE &&
        dos.e_lfanew > 0 && dos.e_lfanew < 0x10000) {
        IMAGE_NT_HEADERS64 nt;
        if (safe_read_proc_mem(mod_base + (uint64_t)(uint32_t)dos.e_lfanew, &nt, sizeof(nt)) &&
            nt.Signature == IMAGE_NT_SIGNATURE &&
            nt.OptionalHeader.SizeOfImage > 0) {
            uint64_t pe_end = mod_base + (uint64_t)nt.OptionalHeader.SizeOfImage;
            if (pe_end > mod_end) mod_end = pe_end;
        }
    }

    WCHAR wpath[512];
    DWORD wlen = GetModuleFileNameW((HMODULE)mbi.AllocationBase, wpath, 512u);
    if (wlen == 0 || wlen >= 512u) {
        return -1;
    }
    wpath[wlen] = L'\0';

    const WCHAR *base_w = wpath;
    for (DWORD i = 0; i < wlen; ++i) {
        if (wpath[i] == L'\\' || wpath[i] == L'/') {
            base_w = &wpath[i + 1u];
        }
    }

    char utf8_name[MOD_NAME_LEN];
    int n = WideCharToMultiByte(
        CP_UTF8, 0, base_w, -1, utf8_name, (int)sizeof(utf8_name), NULL, NULL);
    if (n <= 0) {
        return -1;
    }
    utf8_name[sizeof(utf8_name) - 1u] = '\0';

    int16_t idx = -1;
    AcquireSRWLockExclusive(&g_mod_lock);
    for (uint32_t i = 0; i < g_mod_count; ++i) {
        if (g_mods[i].base == mod_base) {
            if (strcmp(g_mods[i].basename, utf8_name) != 0) {
                g_mods[i].end = mod_end;
                copy_cstr(g_mods[i].basename, sizeof(g_mods[i].basename), utf8_name);
            } else if (mod_end > g_mods[i].end) {
                g_mods[i].end = mod_end;
            }
            InterlockedExchange(&g_mods[i].used_bit, 1);
            idx = (int16_t)i;
            break;
        }
    }
    if (idx < 0) {
        uint32_t slot = 0;
        if (g_mod_count < MOD_CACHE_CAP) {
            slot = g_mod_count;
            g_mod_count += 1u;
        } else {
            // Clock / second-chance LRU eviction so hot core modules stay cached.
            slot = g_mod_evict_next;
            for (uint32_t step = 0; step < MOD_CACHE_CAP; ++step) {
                uint32_t cand = (g_mod_evict_next + step) % MOD_CACHE_CAP;
                if (InterlockedCompareExchange(&g_mods[cand].used_bit, 0, 1) == 0) {
                    slot = cand;
                    break;
                }
            }
            g_mod_evict_next = (slot + 1u) % MOD_CACHE_CAP;
        }
        ModEntry *e = &g_mods[slot];
        e->base = mod_base;
        e->end = mod_end;
        InterlockedExchange(&e->used_bit, 1);
        copy_cstr(e->basename, sizeof(e->basename), utf8_name);
        idx = (int16_t)slot;
    }
    ReleaseSRWLockExclusive(&g_mod_lock);

    if (idx >= 0 && actual_ip < mod_base) return -1;
    return idx;
}

// --- Offline x64 epilog simulation (only used for frame 0 when interrupted mid-epilog) ---
static int try_unwind_epilog_frame0(
    uint64_t rip,
    uint64_t func_start,
    uint64_t func_end,
    uint64_t regs[16],
    const uint8_t *stack_buf,
    uint64_t stack_rsp,
    size_t stack_len,
    uint64_t *out_next_rip)
{
    uint8_t code[48];
    if (!safe_read_proc_mem(rip, code, sizeof(code))) {
        // Near end of executable page: try smaller 16-byte read.
        memset(code, 0, sizeof(code));
        if (!safe_read_proc_mem(rip, code, 16u)) return 0;
    }

    uint64_t tmp_regs[16];
    memcpy(tmp_regs, regs, sizeof(tmp_regs));
    size_t p = 0;

    // Optional stack deallocation at start of epilog:
    // add rsp, imm8 (48 83 C4 xx)
    if (p + 4u <= sizeof(code) && code[p] == 0x48u && code[p + 1u] == 0x83u && code[p + 2u] == 0xC4u) {
        int8_t imm8 = (int8_t)code[p + 3u];
        tmp_regs[ODT_REG_RSP] = (uint64_t)((int64_t)tmp_regs[ODT_REG_RSP] + (int64_t)imm8);
        p += 4u;
    }
    // add rsp, imm32 (48 81 C4 imm32)
    else if (p + 7u <= sizeof(code) && code[p] == 0x48u && code[p + 1u] == 0x81u && code[p + 2u] == 0xC4u) {
        int32_t imm32 = 0;
        memcpy(&imm32, code + p + 3u, 4u);
        tmp_regs[ODT_REG_RSP] = (uint64_t)((int64_t)tmp_regs[ODT_REG_RSP] + (int64_t)imm32);
        p += 7u;
    }
    // lea rsp, [reg + disp8/disp32] (48/49 8D modrm ...)
    else if (p + 4u <= sizeof(code) &&
             (code[p] == 0x48u || code[p] == 0x49u) &&
             code[p + 1u] == 0x8Du &&
             (code[p + 2u] & 0x38u) == 0x20u) {
        uint8_t rex = code[p];
        uint8_t modrm = code[p + 2u];
        uint8_t mod = (uint8_t)(modrm >> 6);
        uint8_t rm = (uint8_t)(modrm & 7u);
        if (rm != 4u) {
            uint32_t src = (uint32_t)rm | ((uint32_t)(rex & 1u) << 3);
            if (mod == 0u && rm != 5u) {
                tmp_regs[ODT_REG_RSP] = tmp_regs[src];
                p += 3u;
            } else if (mod == 1u) {
                int8_t disp8 = (int8_t)code[p + 3u];
                tmp_regs[ODT_REG_RSP] = (uint64_t)((int64_t)tmp_regs[src] + (int64_t)disp8);
                p += 4u;
            } else if (mod == 2u && p + 7u <= sizeof(code)) {
                int32_t disp32 = 0;
                memcpy(&disp32, code + p + 3u, 4u);
                tmp_regs[ODT_REG_RSP] = (uint64_t)((int64_t)tmp_regs[src] + (int64_t)disp32);
                p += 7u;
            }
        } else if (p + 5u <= sizeof(code)) {
            uint8_t sib = code[p + 3u];
            uint8_t sib_idx = (uint8_t)((sib >> 3) & 7u);
            if (sib_idx == 4u) {
                uint32_t base_reg = (uint32_t)(sib & 7u) | ((uint32_t)(rex & 1u) << 3);
                if (mod == 1u) {
                    int8_t disp8 = (int8_t)code[p + 4u];
                    tmp_regs[ODT_REG_RSP] = (uint64_t)((int64_t)tmp_regs[base_reg] + (int64_t)disp8);
                    p += 5u;
                } else if (mod == 2u && p + 8u <= sizeof(code)) {
                    int32_t disp32 = 0;
                    memcpy(&disp32, code + p + 4u, 4u);
                    tmp_regs[ODT_REG_RSP] = (uint64_t)((int64_t)tmp_regs[base_reg] + (int64_t)disp32);
                    p += 8u;
                }
            }
        }
    }

    // Zero or more pop r64 instructions
    for (int pops = 0; pops < 12 && p < sizeof(code); ++pops) {
        if (code[p] >= 0x58u && code[p] <= 0x5Fu) {
            uint32_t reg = (uint32_t)(code[p] - 0x58u);
            uint64_t val = 0;
            if (!read_stack_u64(stack_buf, stack_rsp, stack_len, tmp_regs[ODT_REG_RSP], &val)) {
                return 0;
            }
            tmp_regs[reg] = val;
            tmp_regs[ODT_REG_RSP] += 8ULL;
            p += 1u;
        } else if (p + 1u < sizeof(code) &&
                   code[p] == 0x41u &&
                   code[p + 1u] >= 0x58u && code[p + 1u] <= 0x5Fu) {
            uint32_t reg = 8u + (uint32_t)(code[p + 1u] - 0x58u);
            uint64_t val = 0;
            if (!read_stack_u64(stack_buf, stack_rsp, stack_len, tmp_regs[ODT_REG_RSP], &val)) {
                return 0;
            }
            tmp_regs[reg] = val;
            tmp_regs[ODT_REG_RSP] += 8ULL;
            p += 2u;
        } else {
            break;
        }
    }

    if (p >= sizeof(code)) return 0;

    int matched = 0;
    uint64_t extra_pop = 0;

    if (code[p] == 0xC3u) {
        matched = 1; // ret
    } else if (p + 1u < sizeof(code) && code[p] == 0xF3u && code[p + 1u] == 0xC3u) {
        matched = 1; // rep ret
    } else if (p + 2u < sizeof(code) && code[p] == 0xC2u) {
        uint16_t imm16 = 0;
        memcpy(&imm16, code + p + 1u, 2u);
        extra_pop = (uint64_t)imm16;
        matched = 1; // ret imm16
    } else if (p > 0u && p + 1u < sizeof(code) && code[p] == 0xEBu) {
        int8_t rel8 = (int8_t)code[p + 1u];
        uint64_t target = (uint64_t)((int64_t)(rip + (uint64_t)p + 2ULL) + (int64_t)rel8);
        if (target < func_start || target >= func_end) matched = 1; // tail jmp rel8
    } else if (p > 0u && p + 4u < sizeof(code) && code[p] == 0xE9u) {
        int32_t rel32 = 0;
        memcpy(&rel32, code + p + 1u, 4u);
        uint64_t target = (uint64_t)((int64_t)(rip + (uint64_t)p + 5ULL) + (int64_t)rel32);
        if (target < func_start || target >= func_end) matched = 1; // tail jmp rel32
    } else if (p + 5u < sizeof(code) && code[p] == 0xFFu && code[p + 1u] == 0x25u) {
        matched = 1; // tail jmp [rip+disp32]
    } else if (p + 6u < sizeof(code) && code[p] == 0x48u && code[p + 1u] == 0xFFu && code[p + 2u] == 0x25u) {
        matched = 1; // rex.w tail jmp [rip+disp32]
    } else if (p + 1u < sizeof(code) && code[p] == 0xFFu && (code[p + 1u] & 0xF8u) == 0xE0u) {
        matched = 1; // tail jmp r64
    } else if (p + 2u < sizeof(code) &&
               (code[p] == 0x41u || code[p] == 0x48u || code[p] == 0x49u) &&
               code[p + 1u] == 0xFFu && (code[p + 2u] & 0xF8u) == 0xE0u) {
        matched = 1; // rex tail jmp r64
    }

    if (!matched) return 0;

    uint64_t next_rip = 0;
    if (!read_stack_u64(stack_buf, stack_rsp, stack_len, tmp_regs[ODT_REG_RSP], &next_rip)) {
        return 0;
    }
    tmp_regs[ODT_REG_RSP] += 8ULL + extra_pop;
    memcpy(regs, tmp_regs, sizeof(tmp_regs));
    *out_next_rip = next_rip;
    return 1;
}

// --- Offline x64 UNWIND_INFO frame unwinder (strictly OUTSIDE SuspendThread) ---
static int unwind_frame_seh(
    uint64_t rip,
    uint32_t frame_idx,
    const RUNTIME_FUNCTION *rf_in,
    uint64_t image_base,
    uint64_t regs[16],
    const uint8_t *stack_buf,
    uint64_t stack_rsp,
    size_t stack_len,
    uint64_t *out_next_rip,
    int *out_is_machframe)
{
    if (out_is_machframe) *out_is_machframe = 0;
    RUNTIME_FUNCTION rf_cur;
    if (!rf_in || !safe_read_proc_mem((uint64_t)(uintptr_t)rf_in, &rf_cur, sizeof(rf_cur))) {
        return 0;
    }
    uint64_t func_start = image_base + (uint64_t)rf_cur.BeginAddress;
    uint64_t func_end   = image_base + (uint64_t)rf_cur.EndAddress;

    if (frame_idx == 0u) {
        if (try_unwind_epilog_frame0(
                rip, func_start, func_end, regs, stack_buf, stack_rsp, stack_len, out_next_rip)) {
            return 1;
        }
    }

    int machframe_handled = 0;
    uint64_t mach_next_rip = 0;

    for (int chain = 0; chain < 16; ++chain) {
        // Resolve indirect RUNTIME_FUNCTION chain bit (bit 0 set on UnwindData).
        for (int ind = 0; ind < 8 && (rf_cur.UnwindData & 1u) != 0u; ++ind) {
            uint64_t target_rf_addr = image_base + (uint64_t)(rf_cur.UnwindData & ~1u);
            if (!safe_read_proc_mem(target_rf_addr, &rf_cur, sizeof(rf_cur))) {
                return 0;
            }
        }
        if ((rf_cur.UnwindData & 1u) != 0u) return 0;

        uint64_t ui_addr = image_base + (uint64_t)rf_cur.UnwindData;
        OdtUnwindInfoHeader hdr;
        if (!safe_read_proc_mem(ui_addr, &hdr, sizeof(hdr))) {
            return 0;
        }

        uint8_t version = (uint8_t)(hdr.version_and_flags & 0x7u);
        uint8_t flags   = (uint8_t)(hdr.version_and_flags >> 3);
        if (version != 1u && version != 2u) {
            return 0;
        }

        uint32_t count = (uint32_t)hdr.count_of_codes;
        OdtUnwindCode codes[256];
        if (count > 0u) {
            if (!safe_read_proc_mem(ui_addr + sizeof(hdr), codes, (size_t)count * sizeof(OdtUnwindCode))) {
                return 0;
            }
        }

        uint32_t prolog_off = 0xFFFFFFFFu;
        if (chain == 0 && frame_idx == 0u) {
            uint64_t cur_start = image_base + (uint64_t)rf_cur.BeginAddress;
            if (rip >= cur_start && (rip - cur_start) < (uint64_t)hdr.size_of_prolog) {
                prolog_off = (uint32_t)(rip - cur_start);
            }
        }

        uint32_t frame_reg = (uint32_t)(hdr.frame_reg_and_off & 0xFu);
        uint32_t frame_off = (uint32_t)(hdr.frame_reg_and_off >> 4);

        // Determine if FrameRegister is active at this RIP (needed for SAVE_NONVOL with alloca).
        int fpreg_active = 0;
        if (frame_reg != 0u) {
            if (prolog_off == 0xFFFFFFFFu) {
                fpreg_active = 1;
            } else {
                uint32_t scan = 0;
                while (scan < count) {
                    uint8_t sop = (uint8_t)(codes[scan].op_and_info & 0xFu);
                    uint8_t sinfo = (uint8_t)(codes[scan].op_and_info >> 4);
                    uint32_t sslots = 1u;
                    if (sop == ODT_UWOP_ALLOC_LARGE) sslots = (sinfo == 0u) ? 2u : 3u;
                    else if (sop == ODT_UWOP_SAVE_NONVOL || sop == ODT_UWOP_SPARE_CODE ||
                             sop == ODT_UWOP_SAVE_XMM128) sslots = 2u;
                    else if (sop == ODT_UWOP_SAVE_NONVOL_FAR || sop == ODT_UWOP_SAVE_XMM128_FAR) sslots = 3u;
                    if (sop == ODT_UWOP_SET_FPREG && codes[scan].code_offset <= prolog_off) {
                        fpreg_active = 1;
                        break;
                    }
                    scan += sslots;
                }
            }
        }

        uint32_t i = 0;
        while (i < count) {
            uint8_t op   = (uint8_t)(codes[i].op_and_info & 0xFu);
            uint8_t info = (uint8_t)(codes[i].op_and_info >> 4);
            uint32_t slots = 1u;
            switch (op) {
                case ODT_UWOP_PUSH_NONVOL:     slots = 1u; break;
                case ODT_UWOP_ALLOC_LARGE:     slots = (info == 0u) ? 2u : 3u; break;
                case ODT_UWOP_ALLOC_SMALL:     slots = 1u; break;
                case ODT_UWOP_SET_FPREG:       slots = 1u; break;
                case ODT_UWOP_SAVE_NONVOL:     slots = 2u; break;
                case ODT_UWOP_SAVE_NONVOL_FAR: slots = 3u; break;
                case ODT_UWOP_EPILOG:          slots = 1u; break;
                case ODT_UWOP_SPARE_CODE:      slots = 2u; break;
                case ODT_UWOP_SAVE_XMM128:     slots = 2u; break;
                case ODT_UWOP_SAVE_XMM128_FAR: slots = 3u; break;
                case ODT_UWOP_PUSH_MACHFRAME:  slots = 1u; break;
                default: return 0;
            }
            if (i + slots > count) return 0;

            if (op != ODT_UWOP_EPILOG && (uint32_t)codes[i].code_offset <= prolog_off) {
                switch (op) {
                    case ODT_UWOP_PUSH_NONVOL: {
                        uint64_t val = 0;
                        if (read_stack_u64(stack_buf, stack_rsp, stack_len, regs[ODT_REG_RSP], &val)) {
                            regs[info] = val;
                        }
                        regs[ODT_REG_RSP] += 8ULL;
                        break;
                    }
                    case ODT_UWOP_ALLOC_LARGE: {
                        uint64_t alloc_sz = 0;
                        if (info == 0u) {
                            uint16_t s1 = 0;
                            memcpy(&s1, &codes[i + 1u], 2u);
                            alloc_sz = (uint64_t)s1 * 8ULL;
                        } else {
                            uint16_t s1 = 0, s2 = 0;
                            memcpy(&s1, &codes[i + 1u], 2u);
                            memcpy(&s2, &codes[i + 2u], 2u);
                            alloc_sz = (uint64_t)s1 | ((uint64_t)s2 << 16);
                        }
                        regs[ODT_REG_RSP] += alloc_sz;
                        break;
                    }
                    case ODT_UWOP_ALLOC_SMALL: {
                        regs[ODT_REG_RSP] += (uint64_t)info * 8ULL + 8ULL;
                        break;
                    }
                    case ODT_UWOP_SET_FPREG: {
                        if (frame_reg != 0u) {
                            regs[ODT_REG_RSP] = regs[frame_reg] - (uint64_t)frame_off * 16ULL;
                            fpreg_active = 0;
                        }
                        break;
                    }
                    case ODT_UWOP_SAVE_NONVOL: {
                        uint16_t s1 = 0;
                        memcpy(&s1, &codes[i + 1u], 2u);
                        uint64_t off = (uint64_t)s1 * 8ULL;
                        uint64_t base = fpreg_active
                            ? (regs[frame_reg] - (uint64_t)frame_off * 16ULL)
                            : regs[ODT_REG_RSP];
                        uint64_t val = 0;
                        if (read_stack_u64(stack_buf, stack_rsp, stack_len, base + off, &val)) {
                            regs[info] = val;
                        }
                        break;
                    }
                    case ODT_UWOP_SAVE_NONVOL_FAR: {
                        uint16_t s1 = 0, s2 = 0;
                        memcpy(&s1, &codes[i + 1u], 2u);
                        memcpy(&s2, &codes[i + 2u], 2u);
                        uint64_t off = (uint64_t)s1 | ((uint64_t)s2 << 16);
                        uint64_t base = fpreg_active
                            ? (regs[frame_reg] - (uint64_t)frame_off * 16ULL)
                            : regs[ODT_REG_RSP];
                        uint64_t val = 0;
                        if (read_stack_u64(stack_buf, stack_rsp, stack_len, base + off, &val)) {
                            regs[info] = val;
                        }
                        break;
                    }
                    case ODT_UWOP_PUSH_MACHFRAME: {
                        uint64_t rip_off = (info != 0u) ? 8ULL : 0ULL;
                        uint64_t rsp_off = (info != 0u) ? 32ULL : 24ULL;
                        uint64_t mrip = 0, mrsp = 0;
                        if (!read_stack_u64(stack_buf, stack_rsp, stack_len, regs[ODT_REG_RSP] + rip_off, &mrip) ||
                            !read_stack_u64(stack_buf, stack_rsp, stack_len, regs[ODT_REG_RSP] + rsp_off, &mrsp)) {
                            return 0;
                        }
                        regs[ODT_REG_RSP] = mrsp;
                        mach_next_rip = mrip;
                        machframe_handled = 1;
                        break;
                    }
                    default:
                        // SPARE_CODE / SAVE_XMM128 / SAVE_XMM128_FAR: no integer reg impact.
                        break;
                }
            }
            i += slots;
        }

        if ((flags & ODT_UNW_FLAG_CHAININFO) != 0u) {
            uint32_t aligned_codes = (count + 1u) & ~1u;
            uint64_t chain_rf_addr = ui_addr + sizeof(hdr) + (uint64_t)aligned_codes * sizeof(OdtUnwindCode);
            if (!safe_read_proc_mem(chain_rf_addr, &rf_cur, sizeof(rf_cur))) {
                return 0;
            }
            continue;
        }
        break;
    }

    if (machframe_handled) {
        if (out_is_machframe) *out_is_machframe = 1;
        *out_next_rip = mach_next_rip;
        return 1;
    }

    uint64_t next_rip = 0;
    if (!read_stack_u64(stack_buf, stack_rsp, stack_len, regs[ODT_REG_RSP], &next_rip)) {
        return 0;
    }
    regs[ODT_REG_RSP] += 8ULL;
    *out_next_rip = next_rip;
    return 1;
}

static int find_crash_mod_lockless(uint64_t ip, const char **out_name, uint64_t *out_rva);
static int lookup_runtime_function_lockless(uint64_t ip, RUNTIME_FUNCTION *out_rf, uint64_t *out_image_base);

static void unwind_offline_ex(
    const CONTEXT *ctx,
    const uint8_t *stack_buf,
    uint64_t stack_rsp,
    size_t stack_len,
    UnwoundStack *out,
    int crash_lockless)
{
    memset(out, 0, sizeof(*out));

    uint64_t regs[16];
    regs[ODT_REG_RAX] = ctx->Rax;
    regs[ODT_REG_RCX] = ctx->Rcx;
    regs[ODT_REG_RDX] = ctx->Rdx;
    regs[ODT_REG_RBX] = ctx->Rbx;
    regs[ODT_REG_RSP] = ctx->Rsp;
    regs[ODT_REG_RBP] = ctx->Rbp;
    regs[ODT_REG_RSI] = ctx->Rsi;
    regs[ODT_REG_RDI] = ctx->Rdi;
    regs[ODT_REG_R8]  = ctx->R8;
    regs[ODT_REG_R9]  = ctx->R9;
    regs[ODT_REG_R10] = ctx->R10;
    regs[ODT_REG_R11] = ctx->R11;
    regs[ODT_REG_R12] = ctx->R12;
    regs[ODT_REG_R13] = ctx->R13;
    regs[ODT_REG_R14] = ctx->R14;
    regs[ODT_REG_R15] = ctx->R15;

    uint64_t rip = ctx->Rip;
    uint64_t prev_jit_rbp = 0;
    int      have_jit_rbp = 0;

    for (uint32_t depth = 0; depth < MAX_STACK_DEPTH; ++depth) {
        if (!is_canonical_user_addr(rip)) break;

        uint64_t lookup_ip = (depth == 0u) ? rip : (rip - 1ULL);
        int16_t mod_idx = -1;
        if (crash_lockless) {
            const char *mname = NULL;
            uint64_t mrva = 0;
            mod_idx = find_crash_mod_lockless(lookup_ip, &mname, &mrva) ? (int16_t)0 : (int16_t)-1;
        } else {
            mod_idx = resolve_module_for_ip(lookup_ip, rip);
        }

        DWORD64 image_base = 0;
        RUNTIME_FUNCTION local_rf;
        PRUNTIME_FUNCTION rf = NULL;
        if (crash_lockless) {
            uint64_t ib = 0;
            if (lookup_runtime_function_lockless(lookup_ip, &local_rf, &ib)) {
                rf = &local_rf;
                image_base = (DWORD64)ib;
            }
        } else {
            rf = RtlLookupFunctionEntry((DWORD64)lookup_ip, &image_base, NULL);
        }

        uint8_t is_jit = (mod_idx < 0) ? 1u : 0u;
        if (!rf && mod_idx < 0) {
            is_jit = 1u;
        }

        out->ips[depth] = rip;
        out->mod_idx[depth] = mod_idx;
        if (is_jit) {
            out->jit_mask |= (1u << depth);
        }
        out->depth = (uint8_t)(depth + 1u);

        uint64_t prev_rsp = regs[ODT_REG_RSP];
        uint64_t next_rip = 0;
        int ok = 0;
        int is_machframe = 0;

        if (rf != NULL) {
            have_jit_rbp = 0;
            ok = unwind_frame_seh(
                rip, depth, rf, (uint64_t)image_base, regs, stack_buf, stack_rsp, stack_len, &next_rip, &is_machframe);
        } else if (mod_idx >= 0 && depth == 0u) {
            // Native leaf function in a PE image (e.g., ntdll syscall stub NtDelayExecution):
            // x64 ABI guarantees return address sits directly at [rsp].
            have_jit_rbp = 0;
            if (read_stack_u64(stack_buf, stack_rsp, stack_len, regs[ODT_REG_RSP], &next_rip)) {
                regs[ODT_REG_RSP] += 8ULL;
                ok = 1;
            }
        } else {
            // No RUNTIME_FUNCTION (Mono JIT frame, code cave, or unannotated frame):
            // Mark JIT and unwind via RBP frame-pointer chain, validating alignment,
            // stack-slice bounds, and strict monotonic progression.
            out->jit_mask |= (1u << depth);
            uint64_t rbp = regs[ODT_REG_RBP];
            int rbp_valid =
                ((rbp & 7ULL) == 0ULL) &&
                (rbp >= regs[ODT_REG_RSP]) &&
                (rbp >= stack_rsp) &&
                ((uint64_t)stack_len >= 16ULL) &&
                (rbp - stack_rsp <= (uint64_t)stack_len - 16ULL) &&
                (!have_jit_rbp || rbp > prev_jit_rbp);

            if (rbp_valid) {
                uint64_t saved_rbp = 0;
                uint64_t saved_rip = 0;
                if (read_stack_u64(stack_buf, stack_rsp, stack_len, rbp, &saved_rbp) &&
                    read_stack_u64(stack_buf, stack_rsp, stack_len, rbp + 8ULL, &saved_rip)) {
                    prev_jit_rbp = rbp;
                    have_jit_rbp = 1;
                    regs[ODT_REG_RSP] = rbp + 16ULL;
                    regs[ODT_REG_RBP] = saved_rbp;
                    next_rip = saved_rip;
                    ok = 1;
                }
            } else if (depth == 0u) {
                // Leaf JIT frame fallback: read [rsp] once as return address.
                if (read_stack_u64(stack_buf, stack_rsp, stack_len, regs[ODT_REG_RSP], &next_rip)) {
                    regs[ODT_REG_RSP] += 8ULL;
                    ok = 1;
                }
            }
        }

        if (!ok || !is_canonical_user_addr(next_rip)) break;
        if (!is_machframe && regs[ODT_REG_RSP] <= prev_rsp) break;
        if (regs[ODT_REG_RSP] <= prev_rsp && next_rip == rip) break;
        rip = next_rip;
    }
}

static void unwind_offline(
    const CONTEXT *ctx,
    const uint8_t *stack_buf,
    uint64_t stack_rsp,
    size_t stack_len,
    UnwoundStack *out)
{
    unwind_offline_ex(ctx, stack_buf, stack_rsp, stack_len, out, 0);
}

// --- Stack aggregation into ThreadSamples (zero malloc) ---
static void record_thread_stack(ThreadSamples *ts, const UnwoundStack *u) {
    ts->sample_count += 1u;
    if (u->depth == 0u) return;

    uint64_t h = mix64(((uint64_t)u->depth << 56) ^ (uint64_t)u->jit_mask);
    for (uint8_t i = 0; i < u->depth; ++i) {
        h = mix64(h ^ u->ips[i]);
    }
    if (h == 0ULL) h = 1ULL;

    for (uint32_t i = 0; i < ts->unique_count; ++i) {
        UniqueStack *s = &ts->stacks[i];
        if (s->hash == h && s->depth == u->depth && s->jit_mask == u->jit_mask) {
            int eq = 1;
            for (uint8_t f = 0; f < u->depth; ++f) {
                if (s->ips[f] != u->ips[f]) { eq = 0; break; }
            }
            if (eq) {
                s->count += 1u;
                return;
            }
        }
    }

    if (ts->unique_count < MAX_UNIQUE_STACKS) {
        UniqueStack *s = &ts->stacks[ts->unique_count++];
        s->count = 1u;
        s->depth = u->depth;
        s->jit_mask = u->jit_mask;
        s->hash = h;
        for (uint8_t f = 0; f < u->depth; ++f) {
            s->ips[f] = u->ips[f];
            s->mod_idx[f] = u->mod_idx[f];
        }
    }
}

static ThreadSamples *find_or_add_event_thread(HangEvent *ev, uint32_t tid, const char *role) {
    for (uint32_t i = 0; i < ev->thread_count; ++i) {
        if (ev->threads[i].tid == tid) return &ev->threads[i];
    }
    if (ev->thread_count >= MAX_WATCHED_THREADS) return NULL;
    ThreadSamples *ts = &ev->threads[ev->thread_count++];
    memset(ts, 0, sizeof(*ts));
    ts->tid = tid;
    copy_cstr(ts->role, sizeof(ts->role), role ? role : "worker");
    return ts;
}

static int sample_one_thread(
    HangEvent *ev,
    uint32_t tid,
    HANDLE hThread,
    const char *role,
    uint8_t *stack_buf,
    size_t stack_buf_cap)
{
    if (!hThread || tid == 0u || tid == g_watchdog_tid) return 0;

    __attribute__((aligned(16))) CONTEXT ctx;
    uint64_t stack_rsp = 0;
    size_t   stack_len = 0;

    if (!capture_thread_snapshot(hThread, &ctx, stack_buf, stack_buf_cap, &stack_rsp, &stack_len)) {
        return 0;
    }

    UnwoundStack unwound;
    unwind_offline(&ctx, stack_buf, stack_rsp, stack_len, &unwound);

    ThreadSamples *ts = find_or_add_event_thread(ev, tid, role);
    if (ts) {
        record_thread_stack(ts, &unwound);
    }
    InterlockedIncrement64(&g_total_samples);
    return 1;
}

// --- Secondary thread discovery (runs lazily once at freeze start, outside suspend) ---
static int wcs_contains_ci(const WCHAR *hay, const WCHAR *needle) {
    if (!hay || !needle || !*needle) return 0;
    size_t nlen = wcslen(needle);
    for (const WCHAR *p = hay; *p; ++p) {
        size_t k = 0;
        while (k < nlen && p[k]) {
            WCHAR a = p[k];
            WCHAR b = needle[k];
            if (a >= L'A' && a <= L'Z') a = (WCHAR)(a + (L'a' - L'A'));
            if (b >= L'A' && b <= L'Z') b = (WCHAR)(b + (L'a' - L'A'));
            if (a != b) break;
            ++k;
        }
        if (k == nlen) return 1;
    }
    return 0;
}

static int match_priority_thread_desc(const WCHAR *wdesc) {
    if (!wdesc || wdesc[0] == L'\0') return 0;
    if (wcs_contains_ci(wdesc, L"UnityGfxDeviceWorker")) return 1;
    if (wcs_contains_ci(wdesc, L"Render")) return 1;
    if (wcs_contains_ci(wdesc, L"FMOD")) return 1;
    if (wcs_contains_ci(wdesc, L"Audio")) return 1;
    if (wcsstr(wdesc, L"GC") != NULL) return 1;
    return 0;
}

static int match_worker_thread_desc(const WCHAR *wdesc) {
    if (!wdesc || wdesc[0] == L'\0') return 0;
    if (wcs_contains_ci(wdesc, L"Job.Worker")) return 1;
    if (wcs_contains_ci(wdesc, L"Background Job")) return 1;
    if (wcs_contains_ci(wdesc, L"Loading.Preload")) return 1;
    if (wcs_contains_ci(wdesc, L"AsyncReadManager")) return 1;
    return 0;
}

static HANDLE open_sampleable_thread(uint32_t tid) {
    HANDLE h = OpenThread(
        THREAD_SUSPEND_RESUME | THREAD_GET_CONTEXT | THREAD_QUERY_INFORMATION,
        FALSE,
        tid);
    if (!h) {
        h = OpenThread(
            THREAD_SUSPEND_RESUME | THREAD_GET_CONTEXT | THREAD_QUERY_LIMITED_INFORMATION,
            FALSE,
            tid);
    }
    return h;
}

static void release_watched_threads(WatchedThread *list, uint32_t *count) {
    for (uint32_t i = 0; i < *count; ++i) {
        if (list[i].owns_handle && list[i].handle) {
            CloseHandle(list[i].handle);
        }
        list[i].handle = NULL;
        list[i].owns_handle = 0;
    }
    *count = 0;
}

static uint32_t build_freeze_watched_threads(WatchedThread *list) {
    uint32_t n = 0;

    // Slot 0: always main thread.
    list[n].tid = g_main_tid;
    list[n].handle = g_main_handle;
    list[n].owns_handle = 0;
    copy_cstr(list[n].role, sizeof(list[n].role), "main");
    n += 1u;

    // Explicit threads registered via OdtHang_RegisterThread.
    RegisteredThread reg_copy[MAX_SECONDARY_THRDS];
    uint32_t reg_n = 0;
    AcquireSRWLockShared(&g_cfg_lock);
    reg_n = g_reg_thread_count;
    if (reg_n > MAX_SECONDARY_THRDS) reg_n = MAX_SECONDARY_THRDS;
    for (uint32_t i = 0; i < reg_n; ++i) {
        reg_copy[i] = g_reg_threads[i];
    }
    ReleaseSRWLockShared(&g_cfg_lock);

    for (uint32_t i = 0; i < reg_n && n < MAX_WATCHED_THREADS; ++i) {
        uint32_t tid = reg_copy[i].tid;
        if (tid == 0u || tid == g_main_tid || tid == g_watchdog_tid) continue;
        HANDLE h = open_sampleable_thread(tid);
        if (!h) continue;
        list[n].tid = tid;
        list[n].handle = h;
        list[n].owns_handle = 1;
        copy_cstr(list[n].role, sizeof(list[n].role), reg_copy[i].role);
        n += 1u;
    }

    // Auto-discover remaining slots via Toolhelp32 + GetThreadDescription.
    // Two-tier priority: always keep Gfx/Render/GC/Audio slots first, then up to MAX_JOB_WORKERS job/loading workers.
    resolve_thread_desc_api();
    if (g_pGetThreadDescription && n < MAX_WATCHED_THREADS) {
        RegisteredThread deferred_workers[MAX_JOB_WORKERS];
        uint32_t deferred_count = 0;

        DWORD pid = GetCurrentProcessId();
        HANDLE snap = CreateToolhelp32Snapshot(TH32CS_SNAPTHREAD, 0);
        if (snap != INVALID_HANDLE_VALUE) {
            THREADENTRY32 te;
            te.dwSize = sizeof(te);
            if (Thread32First(snap, &te)) {
                do {
                    if (n >= MAX_WATCHED_THREADS) break;
                    if (te.th32OwnerProcessID != pid) continue;
                    uint32_t tid = (uint32_t)te.th32ThreadID;
                    if (tid == g_main_tid || tid == g_watchdog_tid) continue;

                    int dup = 0;
                    for (uint32_t k = 0; k < n; ++k) {
                        if (list[k].tid == tid) { dup = 1; break; }
                    }
                    if (dup) continue;

                    HANDLE hq = OpenThread(THREAD_QUERY_LIMITED_INFORMATION, FALSE, tid);
                    if (!hq) continue;
                    PWSTR wdesc = NULL;
                    HRESULT hr = g_pGetThreadDescription(hq, &wdesc);
                    CloseHandle(hq);

                    if (SUCCEEDED(hr) && wdesc) {
                        int is_prio = match_priority_thread_desc(wdesc);
                        int is_wrk  = (!is_prio && deferred_count < MAX_JOB_WORKERS)
                            ? match_worker_thread_desc(wdesc)
                            : 0;
                        if (is_prio && n < MAX_WATCHED_THREADS) {
                            HANDLE hs = open_sampleable_thread(tid);
                            if (hs) {
                                char role_utf8[ROLE_BUF_LEN];
                                int rn = WideCharToMultiByte(
                                    CP_UTF8, 0, wdesc, -1,
                                    role_utf8, (int)sizeof(role_utf8), NULL, NULL);
                                if (rn <= 0) {
                                    copy_cstr(role_utf8, sizeof(role_utf8), "worker");
                                } else {
                                    role_utf8[sizeof(role_utf8) - 1u] = '\0';
                                }
                                list[n].tid = tid;
                                list[n].handle = hs;
                                list[n].owns_handle = 1;
                                copy_cstr(list[n].role, sizeof(list[n].role), role_utf8);
                                n += 1u;
                            }
                        } else if (is_wrk) {
                            char role_utf8[ROLE_BUF_LEN];
                            int rn = WideCharToMultiByte(
                                CP_UTF8, 0, wdesc, -1,
                                role_utf8, (int)sizeof(role_utf8), NULL, NULL);
                            if (rn <= 0) {
                                copy_cstr(role_utf8, sizeof(role_utf8), "Job.Worker");
                            } else {
                                role_utf8[sizeof(role_utf8) - 1u] = '\0';
                            }
                            deferred_workers[deferred_count].tid = tid;
                            copy_cstr(deferred_workers[deferred_count].role,
                                sizeof(deferred_workers[deferred_count].role), role_utf8);
                            deferred_count += 1u;
                        }
                        LocalFree(wdesc);
                    }
                } while (Thread32Next(snap, &te));
            }
            CloseHandle(snap);
        }

        for (uint32_t w = 0; w < deferred_count && n < MAX_WATCHED_THREADS; ++w) {
            HANDLE hs = open_sampleable_thread(deferred_workers[w].tid);
            if (!hs) continue;
            list[n].tid = deferred_workers[w].tid;
            list[n].handle = hs;
            list[n].owns_handle = 1;
            copy_cstr(list[n].role, sizeof(list[n].role), deferred_workers[w].role);
            n += 1u;
        }
    }

    InterlockedExchange(&g_watched_threads, (LONG)n);
    return n;
}

// --- Dual-mode JSON writer (heap StrBuf for API polling, stack-buffered Win32 FileWriter for unrecovered dumps) ---
typedef struct JsonWriter JsonWriter;
typedef void (*fn_writer_append_t)(JsonWriter *w, const char *data, size_t len);

struct JsonWriter {
    fn_writer_append_t append;
    // Heap StrBuf fields
    char  *buf;
    size_t len;
    size_t cap;
    // FileWriter fields (stack buffer, zero malloc)
    HANDLE hFile;
    char  *fbuf;
    size_t fbuf_len;
    size_t fbuf_cap;
    int    err;
};

static void sb_append(JsonWriter *w, const char *data, size_t len) {
    if (w->err || len == 0u) return;
    if (w->len + len + 1u > w->cap) {
        size_t ncap = w->cap ? w->cap * 2u : 16384u;
        while (ncap < w->len + len + 1u) ncap *= 2u;
        char *nb = (char *)realloc(w->buf, ncap);
        if (!nb) { w->err = 1; return; }
        w->buf = nb;
        w->cap = ncap;
    }
    memcpy(w->buf + w->len, data, len);
    w->len += len;
    w->buf[w->len] = '\0';
}

static void jw_init_heap(JsonWriter *w, size_t init_cap) {
    memset(w, 0, sizeof(*w));
    w->append = sb_append;
    w->buf = (char *)malloc(init_cap);
    if (!w->buf) {
        w->err = 1;
    } else {
        w->cap = init_cap;
        w->buf[0] = '\0';
    }
}

static void fw_flush(JsonWriter *w) {
    if (w->err || w->fbuf_len == 0u) return;
    size_t written_total = 0;
    while (written_total < w->fbuf_len) {
        DWORD chunk = (DWORD)(w->fbuf_len - written_total);
        DWORD written = 0;
        if (!WriteFile(w->hFile, w->fbuf + written_total, chunk, &written, NULL) || written == 0) {
            w->err = 1;
            return;
        }
        written_total += (size_t)written;
    }
    w->fbuf_len = 0;
}

static void fw_append(JsonWriter *w, const char *data, size_t len) {
    if (w->err || len == 0u) return;
    size_t off = 0;
    while (off < len) {
        size_t space = w->fbuf_cap - w->fbuf_len;
        if (space == 0u) {
            fw_flush(w);
            if (w->err) return;
            space = w->fbuf_cap;
        }
        size_t take = len - off;
        if (take > space) take = space;
        memcpy(w->fbuf + w->fbuf_len, data + off, take);
        w->fbuf_len += take;
        off += take;
    }
}

static void jw_init_file(JsonWriter *w, HANDLE hFile, char *stack_buf, size_t stack_buf_cap) {
    memset(w, 0, sizeof(*w));
    w->append = fw_append;
    w->hFile = hFile;
    w->fbuf = stack_buf;
    w->fbuf_cap = stack_buf_cap;
}

static void jw_puts(JsonWriter *w, const char *s) {
    if (!s || w->err) return;
    w->append(w, s, strlen(s));
}

static void jw_printf(JsonWriter *w, const char *fmt, ...) {
    if (w->err) return;
    char tmp[512];
    va_list ap;
    va_start(ap, fmt);
    int n = vsnprintf(tmp, sizeof(tmp), fmt, ap);
    va_end(ap);
    if (n <= 0) return;
    size_t take = ((size_t)n < sizeof(tmp)) ? (size_t)n : (sizeof(tmp) - 1u);
    w->append(w, tmp, take);
}

static void jw_json_str_n(JsonWriter *w, const char *s, size_t max_len) {
    if (!s) {
        jw_puts(w, "null");
        return;
    }
    jw_puts(w, "\"");
    const unsigned char *p = (const unsigned char *)s;
    for (size_t i = 0; i < max_len && p[i]; ++i) {
        unsigned char c = p[i];
        if (c == '\"')      jw_puts(w, "\\\"");
        else if (c == '\\') jw_puts(w, "\\\\");
        else if (c == '\b') jw_puts(w, "\\b");
        else if (c == '\f') jw_puts(w, "\\f");
        else if (c == '\n') jw_puts(w, "\\n");
        else if (c == '\r') jw_puts(w, "\\r");
        else if (c == '\t') jw_puts(w, "\\t");
        else if (c < 0x20u) jw_printf(w, "\\u%04x", (unsigned int)c);
        else if (c < 0x80u) {
            char ch = (char)c;
            w->append(w, &ch, 1u);
        } else {
            // Validate UTF-8 multibyte sequence so fixed-buffer truncation never emits malformed UTF-8 JSON.
            size_t seq_len = 0u;
            if ((c & 0xE0u) == 0xC0u && c >= 0xC2u) seq_len = 2u;
            else if ((c & 0xF0u) == 0xE0u) seq_len = 3u;
            else if ((c & 0xF8u) == 0xF0u && c <= 0xF4u) seq_len = 4u;

            int valid = 0;
            if (seq_len >= 2u && i + seq_len <= max_len) {
                valid = 1;
                for (size_t k = 1u; k < seq_len; ++k) {
                    if (p[i + k] == 0u || (p[i + k] & 0xC0u) != 0x80u) { valid = 0; break; }
                }
                if (valid && seq_len == 3u) {
                    unsigned char c1 = p[i + 1u];
                    if ((c == 0xE0u && c1 < 0xA0u) || (c == 0xEDu && c1 >= 0xA0u)) valid = 0;
                } else if (valid && seq_len == 4u) {
                    unsigned char c1 = p[i + 1u];
                    if ((c == 0xF0u && c1 < 0x90u) || (c == 0xF4u && c1 >= 0x90u)) valid = 0;
                }
            }
            if (valid) {
                w->append(w, (const char *)(p + i), seq_len);
                i += seq_len - 1u;
            } else {
                w->append(w, "\xEF\xBF\xBD", 3u);
            }
        }
    }
    jw_puts(w, "\"");
}

static void jw_json_str(JsonWriter *w, const char *s) {
    if (!s) {
        jw_puts(w, "null");
        return;
    }
    jw_json_str_n(w, s, strlen(s));
}

static void write_event_json(JsonWriter *w, const HangEvent *ev) {
    const char *kind_str = (ev->kind == EVENT_KIND_FREEZE) ? "freeze"
                         : (ev->kind == EVENT_KIND_LOW_FPS) ? "low_fps_burst"
                         : "hitch";
    jw_printf(w,
        "{\"kind\":\"%s\",\"duration_ms\":%.2f,\"frame\":%d,"
        "\"start_qpc\":%llu,\"end_qpc\":%llu,\"qpc_freq\":%llu,"
        "\"recovered\":%s,\"sample_count\":%u,\"in_raid\":%s,\"is_loading\":%s,\"context\":",
        kind_str,
        ev->duration_ms,
        ev->frame,
        (unsigned long long)ev->start_qpc,
        (unsigned long long)ev->end_qpc,
        (unsigned long long)ev->qpc_freq,
        ev->recovered ? "true" : "false",
        ev->sample_count,
        ev->in_raid ? "true" : "false",
        ev->is_loading ? "true" : "false");
    jw_json_str(w, ev->context[0] ? ev->context : "raid");
    jw_puts(w, ",\"screen_type\":");
    jw_json_str(w, ev->screen_type);
    jw_puts(w, ",\"unrecovered_dump_path\":");

    if (ev->unrecovered_dump_path[0] != '\0') {
        jw_json_str(w, ev->unrecovered_dump_path);
    } else {
        jw_puts(w, "null");
    }

    jw_puts(w, ",\"threads\":[");
    uint32_t emitted_threads = 0;
    for (uint32_t t = 0; t < ev->thread_count; ++t) {
        const ThreadSamples *ts = &ev->threads[t];
        if (ts->sample_count == 0u) continue;
        if (emitted_threads > 0u) jw_puts(w, ",");
        emitted_threads += 1u;

        jw_printf(w, "{\"tid\":%u,\"role\":", ts->tid);
        jw_json_str(w, ts->role);
        jw_printf(w, ",\"sample_count\":%u,\"unique_stacks\":[", ts->sample_count);

        // Insertion-sort stack indices by count descending (no malloc, max 64 entries).
        uint32_t order[MAX_UNIQUE_STACKS];
        uint32_t ucnt = ts->unique_count;
        if (ucnt > MAX_UNIQUE_STACKS) ucnt = MAX_UNIQUE_STACKS;
        for (uint32_t i = 0; i < ucnt; ++i) order[i] = i;
        for (uint32_t i = 1u; i < ucnt; ++i) {
            uint32_t key = order[i];
            uint32_t key_cnt = ts->stacks[key].count;
            uint32_t j = i;
            while (j > 0u && ts->stacks[order[j - 1u]].count < key_cnt) {
                order[j] = order[j - 1u];
                --j;
            }
            order[j] = key;
        }

        double denom = (ts->sample_count > 0u) ? (double)ts->sample_count : 1.0;
        for (uint32_t i = 0; i < ucnt; ++i) {
            const UniqueStack *s = &ts->stacks[order[i]];
            if (i > 0u) jw_puts(w, ",");
            double pct = 100.0 * (double)s->count / denom;
            jw_printf(w, "{\"count\":%u,\"pct\":%.2f,\"frames\":[", s->count, pct);

            for (uint8_t f = 0; f < s->depth && f < MAX_STACK_DEPTH; ++f) {
                if (f > 0u) jw_puts(w, ",");
                uint64_t ip = s->ips[f];
                int16_t midx = s->mod_idx[f];
                uint8_t is_jit = (uint8_t)((s->jit_mask >> f) & 1u);

                char mod_name[MOD_NAME_LEN];
                int has_mod = 0;
                uint64_t rva = 0;

                if (midx >= 0) {
                    AcquireSRWLockShared(&g_mod_lock);
                    if ((uint32_t)midx < g_mod_count && ip >= g_mods[midx].base && ip <= g_mods[midx].end) {
                        copy_cstr(mod_name, sizeof(mod_name), g_mods[midx].basename);
                        rva = ip - g_mods[midx].base;
                        has_mod = 1;
                    } else {
                        for (uint32_t k = 0; k < g_mod_count; ++k) {
                            if (ip >= g_mods[k].base && ip <= g_mods[k].end) {
                                copy_cstr(mod_name, sizeof(mod_name), g_mods[k].basename);
                                rva = ip - g_mods[k].base;
                                has_mod = 1;
                                break;
                            }
                        }
                    }
                    ReleaseSRWLockShared(&g_mod_lock);
                }
                if (!has_mod) {
                    is_jit = 1u;
                }

                jw_printf(w, "{\"ip\":\"0x%016llx\",\"module\":", (unsigned long long)ip);
                if (has_mod) {
                    jw_json_str(w, mod_name);
                    jw_printf(w, ",\"rva\":\"0x%llx\"", (unsigned long long)rva);
                } else {
                    jw_puts(w, "null,\"rva\":null");
                }
                jw_printf(w, ",\"is_jit\":%s}", is_jit ? "true" : "false");
            }
            jw_puts(w, "]}");
        }
        jw_puts(w, "]}");
    }
    jw_puts(w, "]}");
}

// --- Native unrecovered dump writer (raw Win32 I/O, zero malloc, never touches Mono) ---
static void create_dirs_recursive_w(WCHAR *path) {
    size_t len = wcslen(path);
    for (size_t i = 0; i < len; ++i) {
        if (path[i] == L'/') path[i] = L'\\';
    }
    for (size_t i = 3u; i < len; ++i) {
        if (path[i] == L'\\') {
            path[i] = L'\0';
            CreateDirectoryW(path, NULL);
            path[i] = L'\\';
        }
    }
    CreateDirectoryW(path, NULL);
}

static int write_unrecovered_dump(HangEvent *ev) {
    if (g_captures_dir[0] == '\0') return 0;

    // Trim trailing slashes from captures_dir.
    char base_dir[CAPTURES_DIR_LEN];
    copy_cstr(base_dir, sizeof(base_dir), g_captures_dir);
    size_t blen = strlen(base_dir);
    while (blen > 0u && (base_dir[blen - 1u] == '\\' || base_dir[blen - 1u] == '/')) {
        base_dir[--blen] = '\0';
    }
    if (blen == 0u) return 0;

    SYSTEMTIME st;
    GetLocalTime(&st);

    char folder_utf8[DUMP_PATH_LEN];
    char file_utf8[DUMP_PATH_LEN];
    WCHAR wfolder[DUMP_PATH_LEN];
    WCHAR wfile[DUMP_PATH_LEN];

    // Ensure parent captures_dir exists first.
    if (MultiByteToWideChar(CP_UTF8, 0, base_dir, -1, wfolder, (int)DUMP_PATH_LEN) <= 0) {
        return 0;
    }
    create_dirs_recursive_w(wfolder);

    // Pick unique timestamp folder (append _N if same-second dump already exists).
    int dir_ok = 0;
    for (int attempt = 0; attempt < 16; ++attempt) {
        if (attempt == 0) {
            snprintf(folder_utf8, sizeof(folder_utf8),
                "%.*s\\%04u%02u%02u-%02u%02u%02u_hang_unrecovered",
                (int)(CAPTURES_DIR_LEN - 1u), base_dir,
                (unsigned)st.wYear, (unsigned)st.wMonth, (unsigned)st.wDay,
                (unsigned)st.wHour, (unsigned)st.wMinute, (unsigned)st.wSecond);
        } else {
            snprintf(folder_utf8, sizeof(folder_utf8),
                "%.*s\\%04u%02u%02u-%02u%02u%02u_hang_unrecovered_%d",
                (int)(CAPTURES_DIR_LEN - 1u), base_dir,
                (unsigned)st.wYear, (unsigned)st.wMonth, (unsigned)st.wDay,
                (unsigned)st.wHour, (unsigned)st.wMinute, (unsigned)st.wSecond,
                attempt);
        }
        if (MultiByteToWideChar(CP_UTF8, 0, folder_utf8, -1, wfolder, (int)DUMP_PATH_LEN) <= 0) {
            return 0;
        }
        if (CreateDirectoryW(wfolder, NULL)) {
            dir_ok = 1;
            break;
        }
        if (GetLastError() != ERROR_ALREADY_EXISTS) {
            return 0;
        }
    }
    if (!dir_ok) return 0;

    snprintf(file_utf8, sizeof(file_utf8), "%.*s\\hang_raw.json",
        (int)(DUMP_PATH_LEN - 20u), folder_utf8);
    if (MultiByteToWideChar(CP_UTF8, 0, file_utf8, -1, wfile, (int)DUMP_PATH_LEN) <= 0) {
        RemoveDirectoryW(wfolder);
        return 0;
    }

    HANDLE hFile = CreateFileW(
        wfile,
        GENERIC_WRITE,
        FILE_SHARE_READ,
        NULL,
        CREATE_ALWAYS,
        FILE_ATTRIBUTE_NORMAL,
        NULL);
    if (hFile == INVALID_HANDLE_VALUE) {
        RemoveDirectoryW(wfolder);
        return 0;
    }

    copy_cstr(ev->unrecovered_dump_path, sizeof(ev->unrecovered_dump_path), file_utf8);

    char stack_fbuf[16384];
    JsonWriter jw;
    jw_init_file(&jw, hFile, stack_fbuf, sizeof(stack_fbuf));
    write_event_json(&jw, ev);
    fw_flush(&jw);
    CloseHandle(hFile);

    if (jw.err) {
        ev->unrecovered_dump_path[0] = '\0';
        DeleteFileW(wfile);
        RemoveDirectoryW(wfolder);
        return 0;
    }

    InterlockedIncrement64(&g_unrecovered_dumps);
    return 1;
}

// --- Completed event ring buffer ---
static void push_completed_event(HangEvent *ev) {
    if (!ev) return;
    if (ev->context[0] == '\0') stamp_event_gameplay_context(ev);
    AcquireSRWLockExclusive(&g_ring_lock);
    LONG cur = InterlockedCompareExchange(&g_ring_count, 0, 0);
    if (cur >= (LONG)EVENT_RING_CAP) {
        g_ring_head = (g_ring_head + 1u) % EVENT_RING_CAP;
        InterlockedIncrement64(&g_dropped_events);
        g_ring[g_ring_tail] = *ev;
        g_ring_tail = (g_ring_tail + 1u) % EVENT_RING_CAP;
    } else {
        g_ring[g_ring_tail] = *ev;
        g_ring_tail = (g_ring_tail + 1u) % EVENT_RING_CAP;
        InterlockedIncrement(&g_ring_count);
    }
    if (ev->kind == EVENT_KIND_FREEZE) {
        InterlockedIncrement64(&g_total_freezes);
    } else if (ev->kind == EVENT_KIND_LOW_FPS) {
        InterlockedIncrement64(&g_total_bursts);
    } else {
        InterlockedIncrement64(&g_total_hitches);
    }
    ReleaseSRWLockExclusive(&g_ring_lock);
}

static void refresh_nvml_cache_if_due(int64_t now_qpc);

// --- Watchdog thread main loop ---
typedef enum WatchState {
    WATCH_IDLE   = 0,
    WATCH_HITCH  = 1,
    WATCH_FREEZE = 2,
    WATCH_BURST  = 3
} WatchState;

static DWORD WINAPI watchdog_thread_proc(LPVOID arg) {
    (void)arg;
    g_watchdog_tid = (uint32_t)GetCurrentThreadId();

    uint8_t stack_buf[STACK_COPY_BYTES];
    WatchedThread freeze_threads[MAX_WATCHED_THREADS];
    uint32_t freeze_thread_count = 0;

    WatchState state = WATCH_IDLE;
    int64_t  last_seen_seq = InterlockedCompareExchange64(&g_hb_seq, 0, 0);
    int64_t  episode_start_qpc = 0;
    int32_t  episode_frame = 0;
    int64_t  hitch_sample1_qpc = 0;
    int      hitch_samples_taken = 0;
    uint32_t burst_samples_taken = 0;
    uint32_t burst_target_samples = 16u;
    uint32_t burst_interval_ms = 40u;
    int      unrecovered_dumped = 0;
    int64_t  next_poll_qpc = 0;

    InterlockedExchange(&g_watched_threads, 1);

    for (;;) {
        DWORD wait_ms = 10u;
        if (state == WATCH_FREEZE || state == WATCH_BURST) {
            uint32_t cap_ms = (state == WATCH_BURST) ? burst_interval_ms : g_poll_ms;
            int64_t now_for_wait = qpc_now();
            if (next_poll_qpc > now_for_wait) {
                int64_t rem_ms = ((next_poll_qpc - now_for_wait) * 1000LL) / g_qpc_freq;
                if (rem_ms < 1) rem_ms = 1;
                if (rem_ms > (int64_t)cap_ms) rem_ms = (int64_t)cap_ms;
                wait_ms = (DWORD)rem_ms;
            } else {
                wait_ms = 1u;
            }
        }

        DWORD wr = WaitForSingleObject(g_stop_event, wait_ms);
        if (wr == WAIT_OBJECT_0 || InterlockedCompareExchange(&g_running, 0, 0) == 0) {
            break;
        }

        int64_t hb_seq      = InterlockedCompareExchange64(&g_hb_seq, 0, 0);
        int32_t hb_suppress = (int32_t)InterlockedCompareExchange(&g_hb_suppress, 0, 0);
        int64_t hb_qpc      = InterlockedCompareExchange64(&g_hb_qpc, 0, 0);
        int32_t hb_frame    = (int32_t)InterlockedCompareExchange(&g_hb_frame, 0, 0);
        int64_t now_qpc     = qpc_now();

        // Keep NVML telemetry cached off Unity's MainThread (~1 Hz when idle & requested).
        if (state == WATCH_IDLE) {
            refresh_nvml_cache_if_due(now_qpc);
        }

        // Suppression pauses stall timing and discards any in-progress accumulation.
        if (hb_suppress != 0) {
            if (state != WATCH_IDLE) {
                if (freeze_thread_count > 0u) {
                    release_watched_threads(freeze_threads, &freeze_thread_count);
                    InterlockedExchange(&g_watched_threads, 1);
                }
                InterlockedExchange(&g_in_stall, 0);
                InterlockedExchange(&g_in_burst, 0);
                InterlockedExchange64(&g_resume_qpc, 0);
                state = WATCH_IDLE;
            }
            InterlockedExchange(&g_burst_req, 0);
            last_seen_seq = hb_seq;
            continue;
        }

        // Did heartbeat resume while we were tracking a hitch or freeze?
        // Note: during WATCH_BURST the main thread is still ticking (slowly), so heartbeats do NOT abort the burst.
        if (hb_seq != last_seen_seq) {
            if (state == WATCH_HITCH || state == WATCH_FREEZE) {
                int64_t resume_qpc = InterlockedExchange64(&g_resume_qpc, 0);
                InterlockedExchange(&g_in_stall, 0);

                int64_t end_qpc = now_qpc;
                if (resume_qpc > episode_start_qpc) {
                    end_qpc = resume_qpc;
                } else if (hb_qpc > episode_start_qpc) {
                    end_qpc = hb_qpc;
                }

                HangEvent *ev = g_cur_event;
                ev->kind = (state == WATCH_FREEZE) ? EVENT_KIND_FREEZE : EVENT_KIND_HITCH;
                ev->start_qpc = (uint64_t)episode_start_qpc;
                ev->end_qpc = (uint64_t)end_qpc;
                ev->qpc_freq = (uint64_t)g_qpc_freq;
                ev->frame = episode_frame;
                ev->recovered = 1u;
                ev->duration_ms = (end_qpc > episode_start_qpc && g_qpc_freq > 0)
                    ? ((double)(end_qpc - episode_start_qpc) * 1000.0 / (double)g_qpc_freq)
                    : 0.0;

                push_completed_event(ev);

                if (freeze_thread_count > 0u) {
                    release_watched_threads(freeze_threads, &freeze_thread_count);
                    InterlockedExchange(&g_watched_threads, 1);
                }
                state = WATCH_IDLE;
            }
            last_seen_seq = hb_seq;
            if (state != WATCH_BURST) {
                // Check whether a sustained low-FPS or on-demand stack burst was requested while idle.
                if (state == WATCH_IDLE && InterlockedCompareExchange(&g_burst_req, 0, 0) != 0) {
                    // Fall through to WATCH_IDLE burst arming below.
                } else {
                    continue;
                }
            }
        }

        // Check stall age (zero if heartbeat just updated this iteration).
        double age_ms = (now_qpc > hb_qpc && g_qpc_freq > 0)
            ? ((double)(now_qpc - hb_qpc) * 1000.0 / (double)g_qpc_freq)
            : 0.0;

        if (state == WATCH_IDLE) {
            if (g_freeze_ms > 0u && age_ms >= (double)g_freeze_ms) {
                memset(g_cur_event, 0, sizeof(*g_cur_event));
                episode_start_qpc = hb_qpc;
                episode_frame = hb_frame;
                unrecovered_dumped = 0;
                InterlockedExchange64(&g_resume_qpc, 0);
                InterlockedExchange(&g_in_stall, 1);

                freeze_thread_count = build_freeze_watched_threads(freeze_threads);
                state = WATCH_FREEZE;

                g_cur_event->sample_count += 1u;
                for (uint32_t t = 0; t < freeze_thread_count; ++t) {
                    sample_one_thread(
                        g_cur_event,
                        freeze_threads[t].tid,
                        freeze_threads[t].handle,
                        freeze_threads[t].role,
                        stack_buf,
                        sizeof(stack_buf));
                }
                next_poll_qpc = qpc_now() + ((int64_t)g_poll_ms * g_qpc_freq) / 1000LL;
            } else if (g_hitch_ms > 0u && age_ms >= (double)g_hitch_ms) {
                memset(g_cur_event, 0, sizeof(*g_cur_event));
                episode_start_qpc = hb_qpc;
                episode_frame = hb_frame;
                unrecovered_dumped = 0;
                hitch_samples_taken = 0;
                InterlockedExchange64(&g_resume_qpc, 0);
                InterlockedExchange(&g_in_stall, 1);

                state = WATCH_HITCH;
                g_cur_event->sample_count += 1u;
                sample_one_thread(
                    g_cur_event, g_main_tid, g_main_handle, "main",
                    stack_buf, sizeof(stack_buf));
                hitch_sample1_qpc = qpc_now();
                hitch_samples_taken = 1;
            } else {
                LONG packed_req = InterlockedExchange(&g_burst_req, 0);
                if (packed_req != 0) {
                    uint32_t req_s = ((uint32_t)packed_req >> 8) & 0xFFu;
                    uint32_t req_iv = ((uint32_t)packed_req >> 16) & 0xFFu;
                    if (req_s < 4u) req_s = 4u;
                    if (req_s > 48u) req_s = 48u;
                    if (req_iv < 20u) req_iv = 20u;
                    if (req_iv > 200u) req_iv = 200u;

                    burst_target_samples = req_s;
                    burst_interval_ms = req_iv;
                    burst_samples_taken = 0u;

                    memset(g_cur_event, 0, sizeof(*g_cur_event));
                    episode_start_qpc = now_qpc;
                    episode_frame = hb_frame;
                    unrecovered_dumped = 0;

                    InterlockedExchange(&g_in_burst, 1);
                    freeze_thread_count = build_freeze_watched_threads(freeze_threads);
                    state = WATCH_BURST;

                    g_cur_event->sample_count += 1u;
                    for (uint32_t t = 0; t < freeze_thread_count; ++t) {
                        sample_one_thread(
                            g_cur_event,
                            freeze_threads[t].tid,
                            freeze_threads[t].handle,
                            freeze_threads[t].role,
                            stack_buf,
                            sizeof(stack_buf));
                    }
                    burst_samples_taken = 1u;
                    next_poll_qpc = qpc_now() + ((int64_t)burst_interval_ms * g_qpc_freq) / 1000LL;
                }
            }
        } else if (state == WATCH_BURST) {
            if (g_freeze_ms > 0u && age_ms >= (double)g_freeze_ms) {
                // Main thread transitioned from slow FPS into a full freeze mid-burst:
                // discard pre-freeze burst stacks and take an immediate freeze sample while reusing freeze_threads.
                memset(g_cur_event, 0, sizeof(*g_cur_event));
                episode_start_qpc = hb_qpc;
                episode_frame = hb_frame;
                unrecovered_dumped = 0;
                InterlockedExchange64(&g_resume_qpc, 0);
                InterlockedExchange(&g_in_stall, 1);
                InterlockedExchange(&g_in_burst, 0);
                state = WATCH_FREEZE;

                g_cur_event->sample_count += 1u;
                for (uint32_t t = 0; t < freeze_thread_count; ++t) {
                    sample_one_thread(
                        g_cur_event,
                        freeze_threads[t].tid,
                        freeze_threads[t].handle,
                        freeze_threads[t].role,
                        stack_buf,
                        sizeof(stack_buf));
                }
                next_poll_qpc = qpc_now() + ((int64_t)g_poll_ms * g_qpc_freq) / 1000LL;
            } else if (now_qpc >= next_poll_qpc) {
                g_cur_event->sample_count += 1u;
                for (uint32_t t = 0; t < freeze_thread_count; ++t) {
                    sample_one_thread(
                        g_cur_event,
                        freeze_threads[t].tid,
                        freeze_threads[t].handle,
                        freeze_threads[t].role,
                        stack_buf,
                        sizeof(stack_buf));
                }
                burst_samples_taken += 1u;
                if (burst_samples_taken >= burst_target_samples) {
                    int64_t end_qpc = qpc_now();
                    HangEvent *ev = g_cur_event;
                    ev->kind = EVENT_KIND_LOW_FPS;
                    ev->start_qpc = (uint64_t)episode_start_qpc;
                    ev->end_qpc = (uint64_t)end_qpc;
                    ev->qpc_freq = (uint64_t)g_qpc_freq;
                    ev->frame = episode_frame;
                    ev->recovered = 1u;
                    ev->duration_ms = (end_qpc > episode_start_qpc && g_qpc_freq > 0)
                        ? ((double)(end_qpc - episode_start_qpc) * 1000.0 / (double)g_qpc_freq)
                        : 0.0;
                    push_completed_event(ev);
                    if (freeze_thread_count > 0u) {
                        release_watched_threads(freeze_threads, &freeze_thread_count);
                        InterlockedExchange(&g_watched_threads, 1);
                    }
                    InterlockedExchange(&g_in_burst, 0);
                    state = WATCH_IDLE;
                } else {
                    next_poll_qpc = qpc_now() + ((int64_t)burst_interval_ms * g_qpc_freq) / 1000LL;
                }
            }
        } else if (state == WATCH_HITCH) {
            if (g_freeze_ms > 0u && age_ms >= (double)g_freeze_ms) {
                freeze_thread_count = build_freeze_watched_threads(freeze_threads);
                state = WATCH_FREEZE;

                g_cur_event->sample_count += 1u;
                for (uint32_t t = 0; t < freeze_thread_count; ++t) {
                    sample_one_thread(
                        g_cur_event,
                        freeze_threads[t].tid,
                        freeze_threads[t].handle,
                        freeze_threads[t].role,
                        stack_buf,
                        sizeof(stack_buf));
                }
                next_poll_qpc = qpc_now() + ((int64_t)g_poll_ms * g_qpc_freq) / 1000LL;
            } else if (hitch_samples_taken == 1) {
                double since_first_ms = (now_qpc > hitch_sample1_qpc && g_qpc_freq > 0)
                    ? ((double)(now_qpc - hitch_sample1_qpc) * 1000.0 / (double)g_qpc_freq)
                    : 0.0;
                if (since_first_ms >= 150.0) {
                    g_cur_event->sample_count += 1u;
                    sample_one_thread(
                        g_cur_event, g_main_tid, g_main_handle, "main",
                        stack_buf, sizeof(stack_buf));
                    hitch_samples_taken = 2;
                }
            }
        } else if (state == WATCH_FREEZE) {
            if (now_qpc >= next_poll_qpc) {
                g_cur_event->sample_count += 1u;
                for (uint32_t t = 0; t < freeze_thread_count; ++t) {
                    sample_one_thread(
                        g_cur_event,
                        freeze_threads[t].tid,
                        freeze_threads[t].handle,
                        freeze_threads[t].role,
                        stack_buf,
                        sizeof(stack_buf));
                }
                next_poll_qpc = qpc_now() + ((int64_t)g_poll_ms * g_qpc_freq) / 1000LL;
            }

            if (g_unrecovered_sec > 0u &&
                !unrecovered_dumped &&
                g_captures_dir[0] != '\0' &&
                age_ms >= (double)g_unrecovered_sec * 1000.0) {
                HangEvent *ev = g_cur_event;
                ev->kind = EVENT_KIND_FREEZE;
                ev->start_qpc = (uint64_t)episode_start_qpc;
                ev->end_qpc = (uint64_t)now_qpc;
                ev->qpc_freq = (uint64_t)g_qpc_freq;
                ev->frame = episode_frame;
                ev->recovered = 0u;
                ev->duration_ms = age_ms;
                stamp_event_gameplay_context(ev);
                // Mark attempted before/regardless of result so I/O failures never storm at 20 Hz.
                unrecovered_dumped = 1;
                (void)write_unrecovered_dump(ev);
            }
        }
    }

    if (freeze_thread_count > 0u) {
        release_watched_threads(freeze_threads, &freeze_thread_count);
    }
    InterlockedExchange(&g_in_stall, 0);
    InterlockedExchange(&g_in_burst, 0);
    InterlockedExchange(&g_watched_threads, 0);
    return 0;
}

// --- Exported C ABI ---
static int32_t stop_locked(void) {
    InterlockedExchange(&g_running, 0);
    if (g_stop_event) {
        SetEvent(g_stop_event);
    }
    if (g_watchdog_thread) {
        DWORD wr = WaitForSingleObject(g_watchdog_thread, 5000u);
        if (wr != WAIT_OBJECT_0) {
            // Keep handles and g_watchdog_tid intact while the thread is still alive.
            return -2;
        }
        CloseHandle(g_watchdog_thread);
        g_watchdog_thread = NULL;
    }
    if (g_stop_event) {
        CloseHandle(g_stop_event);
        g_stop_event = NULL;
    }
    if (g_main_handle) {
        CloseHandle(g_main_handle);
        g_main_handle = NULL;
    }
    g_watchdog_tid = 0;
    InterlockedExchange(&g_in_stall, 0);
    InterlockedExchange(&g_in_burst, 0);
    InterlockedExchange(&g_watched_threads, 0);
    return 0;
}

ODT_EXPORT int32_t OdtHang_Stop(void) {
    AcquireSRWLockExclusive(&g_api_lock);
    int32_t rc = stop_locked();
    ReleaseSRWLockExclusive(&g_api_lock);
    return rc;
}

ODT_EXPORT int32_t OdtHang_Start(
    uint32_t main_tid,
    uint32_t hitch_ms,
    uint32_t freeze_ms,
    uint32_t poll_ms,
    uint32_t unrecovered_sec,
    const char *captures_dir_utf8)
{
    AcquireSRWLockExclusive(&g_api_lock);
    // Cleanly stop any prior watchdog instance before reconfiguring.
    if (stop_locked() != 0) {
        ReleaseSRWLockExclusive(&g_api_lock);
        return -2;
    }
    ensure_qpc_freq();

    if (!ensure_buffers()) {
        ReleaseSRWLockExclusive(&g_api_lock);
        return -2;
    }

    uint32_t target_tid = main_tid ? main_tid : (uint32_t)GetCurrentThreadId();
    HANDLE hMain = open_sampleable_thread(target_tid);
    if (!hMain) {
        ReleaseSRWLockExclusive(&g_api_lock);
        return -1;
    }

    HANDLE hStop = CreateEventW(NULL, TRUE, FALSE, NULL);
    if (!hStop) {
        CloseHandle(hMain);
        ReleaseSRWLockExclusive(&g_api_lock);
        return -3;
    }

    if (poll_ms == 0u) poll_ms = 50u;
    if (poll_ms < 20u) poll_ms = 20u;
    if (poll_ms > 250u) poll_ms = 250u;

    g_main_tid        = target_tid;
    g_hitch_ms        = hitch_ms;
    g_freeze_ms       = freeze_ms;
    g_poll_ms         = poll_ms;
    g_unrecovered_sec = unrecovered_sec;
    copy_cstr(g_captures_dir, sizeof(g_captures_dir), captures_dir_utf8);

    g_main_handle = hMain;
    g_stop_event  = hStop;

    // Reset ring buffer, module cache & stats cleanly for the new session.
    AcquireSRWLockExclusive(&g_ring_lock);
    g_ring_head = 0;
    g_ring_tail = 0;
    InterlockedExchange(&g_ring_count, 0);
    ReleaseSRWLockExclusive(&g_ring_lock);

    AcquireSRWLockExclusive(&g_mod_lock);
    g_mod_count = 0;
    g_mod_evict_next = 0;
    ReleaseSRWLockExclusive(&g_mod_lock);

    InterlockedExchange64(&g_total_hitches, 0);
    InterlockedExchange64(&g_total_freezes, 0);
    InterlockedExchange64(&g_total_bursts, 0);
    InterlockedExchange64(&g_total_samples, 0);
    InterlockedExchange64(&g_suspend_us_max, 0);
    InterlockedExchange64(&g_unrecovered_dumps, 0);
    InterlockedExchange64(&g_dropped_events, 0);
    InterlockedExchange(&g_in_stall, 0);
    InterlockedExchange(&g_in_burst, 0);
    InterlockedExchange64(&g_resume_qpc, 0);
    InterlockedExchange(&g_burst_req, 0);
    g_hb_prev_qpc    = 0;
    g_slow_since_qpc = 0;
    g_slow_frames    = 0;
    g_fast_frames    = 0;
    g_last_burst_qpc = 0;

    int64_t now = qpc_now();
    InterlockedExchange(&g_hb_frame, 0);
    InterlockedExchange(&g_hb_suppress, 0);
    InterlockedExchange64(&g_hb_qpc, (LONGLONG)now);
    InterlockedExchange64(&g_hb_seq, 1);

    InterlockedExchange(&g_running, 1);
    HANDLE hThread = CreateThread(NULL, 0, watchdog_thread_proc, NULL, 0, NULL);
    if (!hThread) {
        InterlockedExchange(&g_running, 0);
        CloseHandle(g_stop_event);
        g_stop_event = NULL;
        CloseHandle(g_main_handle);
        g_main_handle = NULL;
        ReleaseSRWLockExclusive(&g_api_lock);
        return -4;
    }

    g_watchdog_thread = hThread;
    ReleaseSRWLockExclusive(&g_api_lock);
    return 0;
}

ODT_EXPORT void OdtHang_Heartbeat(int32_t frame, uint64_t qpc_ticks, int32_t suppress) {
    int64_t ticks = (qpc_ticks != 0ULL) ? (int64_t)qpc_ticks : qpc_now();
    if (suppress != 0) {
        InterlockedExchange(&g_hb_suppress, 1);
        InterlockedExchange(&g_hb_frame, (LONG)frame);
        InterlockedExchange64(&g_hb_qpc, (LONGLONG)ticks);
        InterlockedIncrement64(&g_hb_seq);
        g_hb_prev_qpc    = 0;
        g_slow_since_qpc = 0;
        g_slow_frames    = 0;
        g_fast_frames    = 0;
    } else {
        int was_in_stall = (InterlockedCompareExchange(&g_in_stall, 0, 0) != 0);
        if (was_in_stall) {
            InterlockedCompareExchange64(&g_resume_qpc, (LONGLONG)ticks, 0);
        }
        InterlockedExchange(&g_hb_frame, (LONG)frame);
        InterlockedExchange64(&g_hb_qpc, (LONGLONG)ticks);
        InterlockedExchange(&g_hb_suppress, 0);
        InterlockedIncrement64(&g_hb_seq);

        // Lock-free sustained low-FPS streak detector (~10 ns/frame on main thread).
        LONG thresh_ms = InterlockedCompareExchange(&g_low_fps_ms, 0, 0);
        LONG armed = InterlockedCompareExchange(&g_low_fps_armed, 0, 0);
        if (thresh_ms > 0 && armed != 0 && g_qpc_freq > 0) {
            if (g_hb_prev_qpc > 0 && ticks > g_hb_prev_qpc) {
                int64_t dt_ms = ((ticks - g_hb_prev_qpc) * 1000LL) / g_qpc_freq;
                int is_discrete_stall = was_in_stall ||
                    (g_hitch_ms > 0u && dt_ms >= (int64_t)g_hitch_ms) ||
                    (g_freeze_ms > 0u && dt_ms >= (int64_t)g_freeze_ms);
                if (is_discrete_stall) {
                    // Do not let a single hitch/freeze poison g_slow_since_qpc into a false burst on recovery.
                    g_slow_since_qpc = 0;
                    g_slow_frames = 0u;
                    g_fast_frames = 0u;
                } else if (dt_ms >= (int64_t)thresh_ms) {
                    if (g_slow_since_qpc == 0) {
                        g_slow_since_qpc = g_hb_prev_qpc;
                        g_slow_frames = 1u;
                        g_fast_frames = 0u;
                    } else {
                        g_slow_frames += 1u;
                    }
                    LONG sustain_ms = InterlockedCompareExchange(&g_low_fps_sustain_ms, 0, 0);
                    if (sustain_ms < 200) sustain_ms = 200;
                    int64_t slow_dur_ms = ((ticks - g_slow_since_qpc) * 1000LL) / g_qpc_freq;
                    if (g_slow_frames >= 4u && slow_dur_ms >= (int64_t)sustain_ms) {
                        LONG cooldown_s = InterlockedCompareExchange(&g_low_fps_cooldown_s, 0, 0);
                        int64_t cooldown_ticks = (int64_t)cooldown_s * g_qpc_freq;
                        if (g_last_burst_qpc == 0 || (ticks - g_last_burst_qpc) >= cooldown_ticks) {
                            if (InterlockedCompareExchange(&g_in_burst, 0, 0) == 0) {
                                uint32_t bs = (uint32_t)InterlockedCompareExchange(&g_low_fps_samples, 0, 0);
                                uint32_t bi = (uint32_t)InterlockedCompareExchange(&g_low_fps_interval_ms, 0, 0);
                                LONG packed = pack_burst_req(1u, bs, bi);
                                if (InterlockedCompareExchange(&g_burst_req, packed, 0) == 0) {
                                    g_last_burst_qpc = ticks;
                                }
                            }
                            g_slow_since_qpc = 0;
                            g_slow_frames = 0u;
                            g_fast_frames = 0u;
                        }
                    }
                } else if (g_slow_since_qpc != 0) {
                    g_fast_frames += 1u;
                    if (g_fast_frames >= 4u) {
                        g_slow_since_qpc = 0;
                        g_slow_frames = 0u;
                        g_fast_frames = 0u;
                    }
                }
            }
            g_hb_prev_qpc = ticks;
        } else {
            g_hb_prev_qpc    = 0;
            g_slow_since_qpc = 0;
            g_slow_frames    = 0u;
            g_fast_frames    = 0u;
        }
    }
}

ODT_EXPORT void OdtHang_ConfigureLowFps(
    uint32_t threshold_ms,
    uint32_t sustain_ms,
    uint32_t cooldown_sec,
    uint32_t samples,
    uint32_t interval_ms)
{
    if (sustain_ms < 200u) sustain_ms = 200u;
    if (sustain_ms > 60000u) sustain_ms = 60000u;
    if (cooldown_sec > 600u) cooldown_sec = 600u;
    if (samples < 4u) samples = 4u;
    if (samples > 48u) samples = 48u;
    if (interval_ms < 20u) interval_ms = 20u;
    if (interval_ms > 200u) interval_ms = 200u;

    InterlockedExchange(&g_low_fps_ms, (LONG)threshold_ms);
    InterlockedExchange(&g_low_fps_sustain_ms, (LONG)sustain_ms);
    InterlockedExchange(&g_low_fps_cooldown_s, (LONG)cooldown_sec);
    InterlockedExchange(&g_low_fps_samples, (LONG)samples);
    InterlockedExchange(&g_low_fps_interval_ms, (LONG)interval_ms);
}

ODT_EXPORT void OdtHang_SetLowFpsArmed(int32_t armed) {
    InterlockedExchange(&g_low_fps_armed, armed ? 1 : 0);
}

ODT_EXPORT int32_t OdtHang_TriggerBurst(uint32_t samples, uint32_t interval_ms) {
    if (InterlockedCompareExchange(&g_running, 0, 0) == 0) return -1;
    if (InterlockedCompareExchange(&g_in_burst, 0, 0) != 0) return 1; // burst already in progress
    if (samples == 0u) samples = (uint32_t)InterlockedCompareExchange(&g_low_fps_samples, 0, 0);
    if (interval_ms == 0u) interval_ms = (uint32_t)InterlockedCompareExchange(&g_low_fps_interval_ms, 0, 0);

    LONG packed = pack_burst_req(2u, samples, interval_ms);
    if (InterlockedCompareExchange(&g_burst_req, packed, 0) != 0) {
        return 1; // burst already queued
    }
    return 0;
}

static int is_thread_alive(uint32_t tid) {
    HANDLE h = OpenThread(SYNCHRONIZE, FALSE, tid);
    if (!h) return 0;
    DWORD wr = WaitForSingleObject(h, 0);
    CloseHandle(h);
    return (wr == WAIT_TIMEOUT) ? 1 : 0;
}

ODT_EXPORT int32_t OdtHang_RegisterThread(uint32_t tid, const char *role_utf8) {
    if (tid == 0u) return -1;
    const char *role = (role_utf8 && role_utf8[0]) ? role_utf8 : "worker";

    AcquireSRWLockExclusive(&g_cfg_lock);
    for (uint32_t i = 0; i < g_reg_thread_count; ++i) {
        if (g_reg_threads[i].tid == tid) {
            copy_cstr(g_reg_threads[i].role, sizeof(g_reg_threads[i].role), role);
            ReleaseSRWLockExclusive(&g_cfg_lock);
            return 0;
        }
    }
    if (g_reg_thread_count >= MAX_SECONDARY_THRDS) {
        // Evict any exited thread slot before failing.
        for (uint32_t i = 0; i < g_reg_thread_count; ++i) {
            if (!is_thread_alive(g_reg_threads[i].tid)) {
                g_reg_threads[i].tid = tid;
                copy_cstr(g_reg_threads[i].role, sizeof(g_reg_threads[i].role), role);
                ReleaseSRWLockExclusive(&g_cfg_lock);
                return 0;
            }
        }
        ReleaseSRWLockExclusive(&g_cfg_lock);
        return -2;
    }
    g_reg_threads[g_reg_thread_count].tid = tid;
    copy_cstr(g_reg_threads[g_reg_thread_count].role,
        sizeof(g_reg_threads[g_reg_thread_count].role),
        role);
    g_reg_thread_count += 1u;
    ReleaseSRWLockExclusive(&g_cfg_lock);
    return 0;
}

ODT_EXPORT int32_t OdtHang_GetPendingEventCount(void) {
    return (int32_t)InterlockedCompareExchange(&g_ring_count, 0, 0);
}

ODT_EXPORT int32_t OdtHang_PollEventsJson(char **out_json) {
    if (!out_json) return -1;
    *out_json = NULL;

    JsonWriter jw;
    jw_init_heap(&jw, 32768u);
    if (jw.err) {
        free(jw.buf);
        return -4;
    }

    AcquireSRWLockShared(&g_api_lock);
    int running = (InterlockedCompareExchange(&g_running, 0, 0) != 0) ? 1 : 0;
    uint32_t main_tid  = g_main_tid;
    uint32_t hitch_ms  = g_hitch_ms;
    uint32_t freeze_ms = g_freeze_ms;
    ReleaseSRWLockShared(&g_api_lock);

    AcquireSRWLockExclusive(&g_ring_lock);
    uint64_t total_hitches  = (uint64_t)InterlockedCompareExchange64(&g_total_hitches, 0, 0);
    uint64_t total_freezes  = (uint64_t)InterlockedCompareExchange64(&g_total_freezes, 0, 0);
    uint64_t total_bursts   = (uint64_t)InterlockedCompareExchange64(&g_total_bursts, 0, 0);
    uint64_t dropped_events = (uint64_t)InterlockedCompareExchange64(&g_dropped_events, 0, 0);

    jw_printf(&jw,
        "{\"running\":%s,\"main_tid\":%u,\"hitch_ms\":%u,\"freeze_ms\":%u,"
        "\"total_hitches\":%llu,\"total_freezes\":%llu,\"total_bursts\":%llu,\"dropped_events\":%llu,\"events\":[",
        running ? "true" : "false",
        main_tid,
        hitch_ms,
        freeze_ms,
        (unsigned long long)total_hitches,
        (unsigned long long)total_freezes,
        (unsigned long long)total_bursts,
        (unsigned long long)dropped_events);

    LONG count = InterlockedCompareExchange(&g_ring_count, 0, 0);
    if (g_ring && count > 0) {
        uint32_t idx = g_ring_head;
        for (LONG i = 0; i < count; ++i) {
            if (i > 0) jw_puts(&jw, ",");
            write_event_json(&jw, &g_ring[idx]);
            idx = (idx + 1u) % EVENT_RING_CAP;
        }
        g_ring_head = 0;
        g_ring_tail = 0;
        InterlockedExchange(&g_ring_count, 0);
    }
    ReleaseSRWLockExclusive(&g_ring_lock);

    jw_puts(&jw, "]}");

    if (jw.err) {
        free(jw.buf);
        return -4;
    }
    *out_json = jw.buf;
    return 0;
}

ODT_EXPORT int32_t OdtHang_GetStatsJson(char **out_json) {
    if (!out_json) return -1;
    *out_json = NULL;

    JsonWriter jw;
    jw_init_heap(&jw, 1024u);
    if (jw.err) {
        free(jw.buf);
        return -4;
    }

    AcquireSRWLockShared(&g_api_lock);
    int running = (InterlockedCompareExchange(&g_running, 0, 0) != 0) ? 1 : 0;
    uint32_t main_tid        = g_main_tid;
    uint32_t hitch_ms        = g_hitch_ms;
    uint32_t freeze_ms       = g_freeze_ms;
    uint32_t poll_ms         = g_poll_ms;
    uint32_t unrecovered_sec = g_unrecovered_sec;
    ReleaseSRWLockShared(&g_api_lock);

    uint64_t total_hitches     = (uint64_t)InterlockedCompareExchange64(&g_total_hitches, 0, 0);
    uint64_t total_freezes     = (uint64_t)InterlockedCompareExchange64(&g_total_freezes, 0, 0);
    uint64_t total_bursts      = (uint64_t)InterlockedCompareExchange64(&g_total_bursts, 0, 0);
    uint64_t total_samples     = (uint64_t)InterlockedCompareExchange64(&g_total_samples, 0, 0);
    uint64_t suspend_us_max    = (uint64_t)InterlockedCompareExchange64(&g_suspend_us_max, 0, 0);
    uint64_t unrecovered_dumps = (uint64_t)InterlockedCompareExchange64(&g_unrecovered_dumps, 0, 0);
    uint64_t dropped_events    = (uint64_t)InterlockedCompareExchange64(&g_dropped_events, 0, 0);
    uint32_t watched_threads   = (uint32_t)InterlockedCompareExchange(&g_watched_threads, 0, 0);
    uint32_t low_fps_ms        = (uint32_t)InterlockedCompareExchange(&g_low_fps_ms, 0, 0);
    uint32_t low_fps_sustain   = (uint32_t)InterlockedCompareExchange(&g_low_fps_sustain_ms, 0, 0);

    jw_printf(&jw,
        "{\"running\":%s,\"main_tid\":%u,\"hitch_ms\":%u,\"freeze_ms\":%u,"
        "\"poll_ms\":%u,\"unrecovered_sec\":%u,\"low_fps_ms\":%u,\"low_fps_sustain_ms\":%u,"
        "\"total_hitches\":%llu,\"total_freezes\":%llu,\"total_bursts\":%llu,"
        "\"total_samples\":%llu,\"suspend_us_max\":%llu,"
        "\"unrecovered_dumps\":%llu,\"dropped_events\":%llu,\"watched_threads\":%u}",
        running ? "true" : "false",
        main_tid,
        hitch_ms,
        freeze_ms,
        poll_ms,
        unrecovered_sec,
        low_fps_ms,
        low_fps_sustain,
        (unsigned long long)total_hitches,
        (unsigned long long)total_freezes,
        (unsigned long long)total_bursts,
        (unsigned long long)total_samples,
        (unsigned long long)suspend_us_max,
        (unsigned long long)unrecovered_dumps,
        (unsigned long long)dropped_events,
        watched_threads);

    if (jw.err) {
        free(jw.buf);
        return -4;
    }
    *out_json = jw.buf;
    return 0;
}

ODT_EXPORT void OdtHang_FreeString(char *ptr) {
    free(ptr);
}

// --- DXGI IDXGIAdapter3 VRAM query (zero extra SDK link libs; dynamic LoadLibraryW) ---
#define ODT_DXGI_ADAPTER_FLAG_SOFTWARE 0x2u

typedef struct OdtDxgiVideoMemoryInfo {
    uint64_t Budget;
    uint64_t CurrentUsage;
    uint64_t AvailableForReservation;
    uint64_t CurrentReservation;
} OdtDxgiVideoMemoryInfo;

// Verified against Windows SDK 10.0.26100.0 shared/dxgi.h (DXGI_ADAPTER_DESC1).
typedef struct OdtDxgiAdapterDesc1 {
    WCHAR  Description[128];
    UINT   VendorId;
    UINT   DeviceId;
    UINT   SubSysId;
    UINT   Revision;
    SIZE_T DedicatedVideoMemory;
    SIZE_T DedicatedSystemMemory;
    SIZE_T SharedSystemMemory;
    LUID   AdapterLuid;
    UINT   Flags;
} OdtDxgiAdapterDesc1;

_Static_assert(sizeof(OdtDxgiAdapterDesc1) == 312u, "OdtDxgiAdapterDesc1 size mismatch vs x64 DXGI_ADAPTER_DESC1");

typedef struct OdtDxgiFactory1Vtbl {
    HRESULT (STDMETHODCALLTYPE *QueryInterface)(void *This, const GUID *riid, void **ppv);
    ULONG   (STDMETHODCALLTYPE *AddRef)(void *This);
    ULONG   (STDMETHODCALLTYPE *Release)(void *This);
    void   *SetPrivateData;
    void   *SetPrivateDataInterface;
    void   *GetPrivateData;
    void   *GetParent;
    void   *EnumAdapters;
    void   *MakeWindowAssociation;
    void   *GetWindowAssociation;
    void   *CreateSwapChain;
    void   *CreateSoftwareAdapter;
    HRESULT (STDMETHODCALLTYPE *EnumAdapters1)(void *This, UINT Adapter, void **ppAdapter);
    BOOL    (STDMETHODCALLTYPE *IsCurrent)(void *This);
} OdtDxgiFactory1Vtbl;

typedef struct OdtDxgiFactory1 {
    const OdtDxgiFactory1Vtbl *lpVtbl;
} OdtDxgiFactory1;

// Verified against Windows SDK 10.0.26100.0 shared/dxgi.h (IDXGIAdapter1Vtbl, GetDesc1 at slot 10).
typedef struct OdtDxgiAdapter1Vtbl {
    HRESULT (STDMETHODCALLTYPE *QueryInterface)(void *This, const GUID *riid, void **ppv);
    ULONG   (STDMETHODCALLTYPE *AddRef)(void *This);
    ULONG   (STDMETHODCALLTYPE *Release)(void *This);
    void   *SetPrivateData;
    void   *SetPrivateDataInterface;
    void   *GetPrivateData;
    void   *GetParent;
    void   *EnumOutputs;
    void   *GetDesc;
    void   *CheckInterfaceSupport;
    HRESULT (STDMETHODCALLTYPE *GetDesc1)(void *This, OdtDxgiAdapterDesc1 *pDesc);
} OdtDxgiAdapter1Vtbl;

typedef struct OdtDxgiAdapter1 {
    const OdtDxgiAdapter1Vtbl *lpVtbl;
} OdtDxgiAdapter1;

// Verified against Windows SDK 10.0.26100.0 shared/dxgi1_4.h (IDXGIAdapter3Vtbl, QueryVideoMemoryInfo at slot 14).
typedef struct OdtDxgiAdapter3Vtbl {
    HRESULT (STDMETHODCALLTYPE *QueryInterface)(void *This, const GUID *riid, void **ppv);
    ULONG   (STDMETHODCALLTYPE *AddRef)(void *This);
    ULONG   (STDMETHODCALLTYPE *Release)(void *This);
    void   *SetPrivateData;
    void   *SetPrivateDataInterface;
    void   *GetPrivateData;
    void   *GetParent;
    void   *EnumOutputs;
    void   *GetDesc;
    void   *CheckInterfaceSupport;
    HRESULT (STDMETHODCALLTYPE *GetDesc1)(void *This, OdtDxgiAdapterDesc1 *pDesc);
    void   *GetDesc2;
    void   *RegisterHardwareContentProtectionTeardownStatusEvent;
    void   *UnregisterHardwareContentProtectionTeardownStatus;
    HRESULT (STDMETHODCALLTYPE *QueryVideoMemoryInfo)(
        void *This,
        UINT node_index,
        UINT segment_group,
        OdtDxgiVideoMemoryInfo *memory_info);
} OdtDxgiAdapter3Vtbl;

typedef struct OdtDxgiAdapter3 {
    const OdtDxgiAdapter3Vtbl *lpVtbl;
} OdtDxgiAdapter3;

typedef HRESULT (WINAPI *fn_CreateDXGIFactory1_t)(const GUID *riid, void **ppFactory);

static const GUID kIID_IDXGIFactory1 = {
    0x770aae78u, 0xf26fu, 0x4dbau, { 0xa8u, 0x29u, 0x25u, 0x3cu, 0x83u, 0xd1u, 0xb3u, 0x87u }
};
static const GUID kIID_IDXGIAdapter3 = {
    0x645967a4u, 0x1392u, 0x4310u, { 0xa7u, 0x98u, 0x80u, 0x53u, 0xceu, 0x3eu, 0x93u, 0xfdu }
};

static SRWLOCK          g_dxgi_lock         = SRWLOCK_INIT;
static HMODULE          g_dxgi_mod          = NULL;
static OdtDxgiAdapter3 *g_dxgi_adapter      = NULL;
static uint32_t         g_dxgi_best_vendor  = 0u;
static int              g_dxgi_unavailable  = 0;

static int acquire_dxgi_adapter_locked(void) {
    if (g_dxgi_adapter) return 1;
    if (g_dxgi_unavailable) return 0;

    if (!g_dxgi_mod) {
        g_dxgi_mod = LoadLibraryW(L"dxgi.dll");
        if (!g_dxgi_mod) {
            g_dxgi_unavailable = 1;
            return 0;
        }
    }

    fn_CreateDXGIFactory1_t pCreateFactory1 =
        (fn_CreateDXGIFactory1_t)(void *)GetProcAddress(g_dxgi_mod, "CreateDXGIFactory1");
    if (!pCreateFactory1) return 0;

    OdtDxgiFactory1 *factory = NULL;
    HRESULT hr = pCreateFactory1(&kIID_IDXGIFactory1, (void **)&factory);
    if (FAILED(hr) || !factory) return 0;

    OdtDxgiAdapter3 *best_adapter = NULL;
    uint64_t best_vram = 0;
    uint32_t best_vendor = 0u;

    for (UINT i = 0u; i < 64u; ++i) {
        OdtDxgiAdapter1 *cand = NULL;
        HRESULT ehr = factory->lpVtbl->EnumAdapters1(factory, i, (void **)&cand);
        if (FAILED(ehr) || !cand) {
            break;
        }

        OdtDxgiAdapterDesc1 desc;
        memset(&desc, 0, sizeof(desc));
        HRESULT dhr = cand->lpVtbl->GetDesc1(cand, &desc);
        if (FAILED(dhr) || (desc.Flags & ODT_DXGI_ADAPTER_FLAG_SOFTWARE) != 0u) {
            cand->lpVtbl->Release(cand);
            continue;
        }

        OdtDxgiAdapter3 *cand3 = NULL;
        HRESULT qhr = cand->lpVtbl->QueryInterface(cand, &kIID_IDXGIAdapter3, (void **)&cand3);
        cand->lpVtbl->Release(cand);
        if (FAILED(qhr) || !cand3) {
            continue;
        }

        uint64_t vram = (uint64_t)desc.DedicatedVideoMemory;
        if (!best_adapter || vram > best_vram) {
            if (best_adapter) {
                best_adapter->lpVtbl->Release(best_adapter);
            }
            best_adapter = cand3;
            best_vram = vram;
            best_vendor = (uint32_t)desc.VendorId;
        } else {
            cand3->lpVtbl->Release(cand3);
        }
    }

    factory->lpVtbl->Release(factory);
    if (!best_adapter) {
        g_dxgi_unavailable = 1;
        return 0;
    }

    g_dxgi_adapter = best_adapter;
    g_dxgi_best_vendor = best_vendor;
    return 1;
}

ODT_EXPORT int32_t OdtHang_QueryVramInfo(
    uint64_t *out_usage_bytes,
    uint64_t *out_budget_bytes,
    uint64_t *out_nonlocal_usage_bytes,
    uint64_t *out_nonlocal_budget_bytes)
{
    AcquireSRWLockExclusive(&g_dxgi_lock);

    int32_t rc = -1;
    for (int attempt = 0; attempt < 2; ++attempt) {
        if (!acquire_dxgi_adapter_locked()) {
            rc = -2;
            break;
        }

        OdtDxgiVideoMemoryInfo local_info;
        OdtDxgiVideoMemoryInfo nonlocal_info;
        memset(&local_info, 0, sizeof(local_info));
        memset(&nonlocal_info, 0, sizeof(nonlocal_info));

        HRESULT hr1 = g_dxgi_adapter->lpVtbl->QueryVideoMemoryInfo(
            g_dxgi_adapter, 0u, 0u /* DXGI_MEMORY_SEGMENT_GROUP_LOCAL */, &local_info);
        HRESULT hr2 = g_dxgi_adapter->lpVtbl->QueryVideoMemoryInfo(
            g_dxgi_adapter, 0u, 1u /* DXGI_MEMORY_SEGMENT_GROUP_NON_LOCAL */, &nonlocal_info);

        if (SUCCEEDED(hr1) && SUCCEEDED(hr2)) {
            if (out_usage_bytes)           *out_usage_bytes           = local_info.CurrentUsage;
            if (out_budget_bytes)          *out_budget_bytes          = local_info.Budget;
            if (out_nonlocal_usage_bytes)  *out_nonlocal_usage_bytes  = nonlocal_info.CurrentUsage;
            if (out_nonlocal_budget_bytes) *out_nonlocal_budget_bytes = nonlocal_info.Budget;
            rc = 0;
            break;
        }

        // Release stale adapter (e.g. after GPU TDR/reset) and retry once.
        g_dxgi_adapter->lpVtbl->Release(g_dxgi_adapter);
        g_dxgi_adapter = NULL;
        rc = -3;
    }

    ReleaseSRWLockExclusive(&g_dxgi_lock);
    return rc;
}

// --- Optional dynamic NVML GPU telemetry (zero extra link libs, zero admin on NVIDIA; safe no-op on AMD/Intel) ---
#define ODT_GPU_FLAG_UTIL      0x01u
#define ODT_GPU_FLAG_GFX_CLK   0x02u
#define ODT_GPU_FLAG_MEM_CLK   0x04u
#define ODT_GPU_FLAG_TEMP      0x08u
#define ODT_GPU_FLAG_POWER     0x10u
#define ODT_GPU_FLAG_THROTTLE  0x20u

typedef struct OdtGpuInfo {
    uint32_t gpu_util_pct;
    uint32_t mem_util_pct;
    uint32_t gpu_clock_mhz;
    uint32_t mem_clock_mhz;
    uint32_t temp_c;
    uint32_t power_mw;
    uint64_t throttle_reasons;
    uint32_t flags;
    uint32_t _pad;
} OdtGpuInfo;

_Static_assert(sizeof(OdtGpuInfo) == 40u, "OdtGpuInfo ABI layout mismatch");

typedef struct OdtNvmlUtilization {
    unsigned int gpu;
    unsigned int memory;
} OdtNvmlUtilization;

typedef struct OdtNvmlMemory {
    uint64_t total;
    uint64_t free;
    uint64_t used;
} OdtNvmlMemory;

typedef int (*fn_nvmlInit_t)(void);
typedef int (*fn_nvmlShutdown_t)(void);
typedef int (*fn_nvmlDeviceGetCount_t)(unsigned int *count);
typedef int (*fn_nvmlDeviceGetHandleByIndex_t)(unsigned int index, void **device);
typedef int (*fn_nvmlDeviceGetMemoryInfo_t)(void *device, OdtNvmlMemory *mem);
typedef int (*fn_nvmlDeviceGetUtilizationRates_t)(void *device, OdtNvmlUtilization *util);
typedef int (*fn_nvmlDeviceGetClockInfo_t)(void *device, unsigned int clock_type, unsigned int *clock_mhz);
typedef int (*fn_nvmlDeviceGetTemperature_t)(void *device, unsigned int sensor_type, unsigned int *temp_c);
typedef int (*fn_nvmlDeviceGetPowerUsage_t)(void *device, unsigned int *power_mw);
typedef int (*fn_nvmlDeviceGetThrottleReasons_t)(void *device, uint64_t *reasons);

static SRWLOCK                            g_nvml_lock = SRWLOCK_INIT;
static SRWLOCK                            g_nvml_cache_lock = SRWLOCK_INIT;
static volatile LONG                      g_nvml_requested = 0;
static volatile LONGLONG                  g_nvml_cache_qpc = 0;
static OdtGpuInfo                         g_nvml_cache;
static int32_t                            g_nvml_cache_rc = -3;
static int                                g_nvml_state = 0; // 0=uninit, 1=ready, -1=unavailable
static HMODULE                            g_nvml_mod = NULL;
static void                              *g_nvml_dev = NULL;
static fn_nvmlDeviceGetUtilizationRates_t g_nvml_get_util = NULL;
static fn_nvmlDeviceGetClockInfo_t        g_nvml_get_clock = NULL;
static fn_nvmlDeviceGetTemperature_t      g_nvml_get_temp = NULL;
static fn_nvmlDeviceGetPowerUsage_t       g_nvml_get_power = NULL;
static fn_nvmlDeviceGetThrottleReasons_t  g_nvml_get_throttle = NULL;

static int init_nvml_locked(void) {
    if (g_nvml_state != 0) return (g_nvml_state == 1) ? 1 : 0;

    // If DXGI already identified a non-NVIDIA primary discrete GPU, skip NVML.
    AcquireSRWLockShared(&g_dxgi_lock);
    uint32_t dxgi_vendor = g_dxgi_best_vendor;
    ReleaseSRWLockShared(&g_dxgi_lock);
    if (dxgi_vendor != 0u && dxgi_vendor != 0x10DEu) {
        g_nvml_state = -1;
        return 0;
    }

    HMODULE h = LoadLibraryExW(L"nvml.dll", NULL, LOAD_LIBRARY_SEARCH_SYSTEM32);
    if (!h) {
        WCHAR fallback[MAX_PATH];
        DWORD n = ExpandEnvironmentStringsW(L"%ProgramFiles%\\NVIDIA Corporation\\NVSMI\\nvml.dll", fallback, MAX_PATH);
        if (n > 0u && n < MAX_PATH) {
            h = LoadLibraryExW(fallback, NULL, LOAD_LIBRARY_SEARCH_DLL_LOAD_DIR | LOAD_LIBRARY_SEARCH_SYSTEM32);
        }
    }
    if (!h) {
        g_nvml_state = -1;
        return 0;
    }

    fn_nvmlInit_t pInit = (fn_nvmlInit_t)(void *)GetProcAddress(h, "nvmlInit_v2");
    if (!pInit) pInit = (fn_nvmlInit_t)(void *)GetProcAddress(h, "nvmlInit");
    fn_nvmlShutdown_t pShutdown = (fn_nvmlShutdown_t)(void *)GetProcAddress(h, "nvmlShutdown");
    fn_nvmlDeviceGetCount_t pCount = (fn_nvmlDeviceGetCount_t)(void *)GetProcAddress(h, "nvmlDeviceGetCount_v2");
    if (!pCount) pCount = (fn_nvmlDeviceGetCount_t)(void *)GetProcAddress(h, "nvmlDeviceGetCount");
    fn_nvmlDeviceGetHandleByIndex_t pHandle =
        (fn_nvmlDeviceGetHandleByIndex_t)(void *)GetProcAddress(h, "nvmlDeviceGetHandleByIndex_v2");
    if (!pHandle) pHandle =
        (fn_nvmlDeviceGetHandleByIndex_t)(void *)GetProcAddress(h, "nvmlDeviceGetHandleByIndex");

    if (!pInit || !pCount || !pHandle || pInit() != 0) {
        FreeLibrary(h);
        g_nvml_state = -1;
        return 0;
    }

    unsigned int count = 0;
    if (pCount(&count) != 0 || count == 0u) {
        if (pShutdown) pShutdown();
        FreeLibrary(h);
        g_nvml_state = -1;
        return 0;
    }

    fn_nvmlDeviceGetMemoryInfo_t pMem =
        (fn_nvmlDeviceGetMemoryInfo_t)(void *)GetProcAddress(h, "nvmlDeviceGetMemoryInfo");
    void *best_dev = NULL;
    uint64_t best_mem = 0;
    unsigned int lim = (count > 16u) ? 16u : count;
    for (unsigned int i = 0; i < lim; ++i) {
        void *cand = NULL;
        if (pHandle(i, &cand) != 0 || !cand) continue;
        uint64_t total_mem = 0;
        if (pMem) {
            OdtNvmlMemory mi;
            memset(&mi, 0, sizeof(mi));
            if (pMem(cand, &mi) == 0) total_mem = mi.total;
        }
        if (!best_dev || total_mem > best_mem) {
            best_dev = cand;
            best_mem = total_mem;
        }
    }
    if (!best_dev) {
        if (pShutdown) pShutdown();
        FreeLibrary(h);
        g_nvml_state = -1;
        return 0;
    }

    g_nvml_mod = h;
    g_nvml_dev = best_dev;
    g_nvml_get_util = (fn_nvmlDeviceGetUtilizationRates_t)(void *)GetProcAddress(h, "nvmlDeviceGetUtilizationRates");
    g_nvml_get_clock = (fn_nvmlDeviceGetClockInfo_t)(void *)GetProcAddress(h, "nvmlDeviceGetClockInfo");
    g_nvml_get_temp = (fn_nvmlDeviceGetTemperature_t)(void *)GetProcAddress(h, "nvmlDeviceGetTemperature");
    g_nvml_get_power = (fn_nvmlDeviceGetPowerUsage_t)(void *)GetProcAddress(h, "nvmlDeviceGetPowerUsage");
    g_nvml_get_throttle = (fn_nvmlDeviceGetThrottleReasons_t)(void *)GetProcAddress(h, "nvmlDeviceGetCurrentClocksEventReasons");
    if (!g_nvml_get_throttle) {
        g_nvml_get_throttle = (fn_nvmlDeviceGetThrottleReasons_t)(void *)GetProcAddress(h, "nvmlDeviceGetCurrentClocksThrottleReasons");
    }
    g_nvml_state = 1;
    return 1;
}

static int32_t poll_nvml_hardware_and_cache(int64_t now_qpc, OdtGpuInfo *out_snap) {
    OdtGpuInfo info;
    memset(&info, 0, sizeof(info));

    AcquireSRWLockExclusive(&g_nvml_lock);
    int ready = init_nvml_locked();
    int32_t rc = -2;
    if (ready) {
        uint32_t flags = 0u;
        if (g_nvml_get_util) {
            OdtNvmlUtilization u;
            memset(&u, 0, sizeof(u));
            if (g_nvml_get_util(g_nvml_dev, &u) == 0) {
                info.gpu_util_pct = (uint32_t)u.gpu;
                info.mem_util_pct = (uint32_t)u.memory;
                flags |= ODT_GPU_FLAG_UTIL;
            }
        }
        if (g_nvml_get_clock) {
            unsigned int gfx = 0, mem = 0;
            if (g_nvml_get_clock(g_nvml_dev, 0u /* NVML_CLOCK_GRAPHICS */, &gfx) == 0) {
                info.gpu_clock_mhz = (uint32_t)gfx;
                flags |= ODT_GPU_FLAG_GFX_CLK;
            }
            if (g_nvml_get_clock(g_nvml_dev, 2u /* NVML_CLOCK_MEM */, &mem) == 0) {
                info.mem_clock_mhz = (uint32_t)mem;
                flags |= ODT_GPU_FLAG_MEM_CLK;
            }
        }
        if (g_nvml_get_temp) {
            unsigned int temp = 0;
            if (g_nvml_get_temp(g_nvml_dev, 0u /* NVML_TEMPERATURE_GPU */, &temp) == 0) {
                info.temp_c = (uint32_t)temp;
                flags |= ODT_GPU_FLAG_TEMP;
            }
        }
        if (g_nvml_get_power) {
            unsigned int mw = 0;
            if (g_nvml_get_power(g_nvml_dev, &mw) == 0) {
                info.power_mw = (uint32_t)mw;
                flags |= ODT_GPU_FLAG_POWER;
            }
        }
        if (g_nvml_get_throttle) {
            uint64_t reasons = 0;
            if (g_nvml_get_throttle(g_nvml_dev, &reasons) == 0) {
                info.throttle_reasons = reasons;
                flags |= ODT_GPU_FLAG_THROTTLE;
            }
        }
        info.flags = flags;
        rc = (flags != 0u) ? 0 : -3;
    }
    ReleaseSRWLockExclusive(&g_nvml_lock);

    AcquireSRWLockExclusive(&g_nvml_cache_lock);
    g_nvml_cache = info;
    g_nvml_cache_rc = rc;
    ReleaseSRWLockExclusive(&g_nvml_cache_lock);
    InterlockedExchange64(&g_nvml_cache_qpc, (LONGLONG)now_qpc);

    if (out_snap) *out_snap = info;
    return rc;
}

static void refresh_nvml_cache_if_due(int64_t now_qpc) {
    if (InterlockedCompareExchange(&g_nvml_requested, 0, 0) == 0) return;
    int64_t last_qpc = (int64_t)InterlockedCompareExchange64(&g_nvml_cache_qpc, 0, 0);
    if (last_qpc != 0 && g_qpc_freq > 0) {
        int64_t dt_ms = ((now_qpc - last_qpc) * 1000LL) / g_qpc_freq;
        if (dt_ms < 1000LL) return;
    }
    (void)poll_nvml_hardware_and_cache(now_qpc, NULL);
}

ODT_EXPORT int32_t OdtHang_QueryGpuInfo(OdtGpuInfo *out_info) {
    if (!out_info) return -1;
    memset(out_info, 0, sizeof(*out_info));
    InterlockedExchange(&g_nvml_requested, 1);

    // When the background watchdog thread is running, return its ~1 Hz cached snapshot
    // immediately so synchronous NVML ioctls never stall Unity's MainThread.
    if (InterlockedCompareExchange(&g_running, 0, 0) != 0) {
        if (InterlockedCompareExchange64(&g_nvml_cache_qpc, 0, 0) == 0) {
            return -3;
        }
        AcquireSRWLockShared(&g_nvml_cache_lock);
        *out_info = g_nvml_cache;
        int32_t rc = g_nvml_cache_rc;
        ReleaseSRWLockShared(&g_nvml_cache_lock);
        return rc;
    }

    return poll_nvml_hardware_and_cache(qpc_now(), out_info);
}

ODT_EXPORT uint32_t OdtHang_CaptureBacktrace(uint32_t skip_frames, uint64_t *out_ips, uint32_t max_frames) {
    if (!out_ips || max_frames == 0u) return 0u;
    if (max_frames > 64u) max_frames = 64u;
    void *frames[64];
    USHORT captured = RtlCaptureStackBackTrace((ULONG)(skip_frames + 1u), (ULONG)max_frames, frames, NULL);
    for (USHORT i = 0; i < captured; ++i) {
        out_ips[i] = (uint64_t)(uintptr_t)frames[i];
    }
    return (uint32_t)captured;
}

#include "hangwatch_crash.c"
#include "hangwatch_gpu.c"
#include "hangwatch_nprobe.c"
