// Standalone multi-threaded test harness for OdtAllocProf.c (compiles with -DODT_ALLOC_TEST).
#define ODT_ALLOC_TEST
#include "OdtAllocProf.c"

typedef struct FakeImage { const char *name; } FakeImage;
typedef struct FakeClass {
    const char *ns;
    const char *name;
    struct FakeClass *nesting;
    FakeImage *img;
} FakeClass;
typedef struct FakeMethod {
    const char *full_name;
    FakeClass *klass;
} FakeMethod;
typedef struct FakeObj {
    FakeClass *klass;
    uint32_t size;
} FakeObj;

static FakeImage img_corlib = { "mscorlib" };
static FakeImage img_eft    = { "Assembly-CSharp" };
static FakeImage img_mod    = { "SuspiciousMod" };

static FakeClass cls_str   = { "System", "String", NULL, &img_corlib };
static FakeClass cls_bytes = { "System", "Byte[]", NULL, &img_corlib };
static FakeClass cls_eft   = { "EFT", "Packet", NULL, &img_eft };
static FakeClass cls_mod   = { "Suspicious", "Worker", NULL, &img_mod };

static FakeMethod m_str_alloc = { "System.String:FastAllocateString", &cls_str };
static FakeMethod m_eft_tick  = { "EFT.GameWorld:Update", &cls_eft };
static FakeMethod m_mod_bg    = { "Suspicious.Worker:PumpJson", &cls_mod };

static __thread FakeMethod *tl_stack[4];
static __thread int tl_stack_n = 0;

static fn_mono_profiler_method_free_cb_t g_test_method_free_cb = NULL;
static void *fake_prof_create(void *p) { (void)p; static int dummy; return &dummy; }
static int32_t fake_enable_allocs(void) { return 1; }
static void fake_set_cb(void *h, fn_mono_profiler_gc_alloc_cb_t cb) { (void)h; (void)cb; }
static void fake_set_method_free_cb(void *h, fn_mono_profiler_method_free_cb_t cb) { (void)h; g_test_method_free_cb = cb; }
static void *fake_obj_class(void *o) { return ((FakeObj *)o)->klass; }
static uint32_t fake_obj_size(void *o) { return ((FakeObj *)o)->size; }
static const char *fake_cls_name(void *k) { return ((FakeClass *)k)->name; }
static const char *fake_cls_ns(void *k) { return ((FakeClass *)k)->ns; }
static void *fake_cls_nest(void *k) { return ((FakeClass *)k)->nesting; }
static void *fake_cls_img(void *k) { return ((FakeClass *)k)->img; }
static const char *fake_img_name(void *i) { return ((FakeImage *)i)->name; }
static void *fake_method_cls(void *m) { return ((FakeMethod *)m)->klass; }
static char *fake_method_name(void *m, int32_t sig) {
    (void)sig;
    const char *s = ((FakeMethod *)m)->full_name;
    size_t n = strlen(s) + 1;
    char *c = (char *)malloc(n);
    memcpy(c, s, n);
    return c;
}
static void fake_free(void *p) { free(p); }
static void fake_walk(fn_mono_stack_walk_cb_t cb, void *ud) {
    for (int i = 0; i < tl_stack_n; ++i) {
        if (cb(tl_stack[i], i * 4, -1, 1, ud)) break;
    }
}

static DWORD WINAPI bg_worker(LPVOID arg) {
    int n = *(int *)arg;
    tl_stack[0] = &m_str_alloc;
    tl_stack[1] = &m_mod_bg;
    tl_stack_n = 2;
    FakeObj s_obj = { &cls_str, 64 };
    FakeObj b_obj = { &cls_bytes, 4096 };
    for (int i = 0; i < n; ++i) {
        OdtAlloc_TestFireAlloc(&s_obj);
        if ((i & 31) == 0) OdtAlloc_TestFireAlloc(&b_obj);
    }
    return 0;
}

int main(void) {
    MonoApi api = {
        fake_prof_create, fake_enable_allocs, fake_set_cb, fake_set_method_free_cb,
        fake_obj_class, fake_obj_size, fake_cls_name, fake_cls_ns,
        fake_cls_nest, fake_cls_img, fake_img_name,
        fake_walk, fake_method_name, fake_method_cls, fake_free
    };
    OdtAlloc_TestSetApi(&api);
    if (!g_test_method_free_cb) {
        fprintf(stderr, "FAIL: method_free callback was not registered\n");
        return 1;
    }

    uint32_t main_tid = (uint32_t)GetCurrentThreadId();
    if (OdtAlloc_Start(main_tid, 5000, 4096, 1024, 1) != 0) {
        fprintf(stderr, "FAIL: Start failed\n");
        return 1;
    }

    int bg_iters = 10000;
    HANDLE t1 = CreateThread(NULL, 0, bg_worker, &bg_iters, 0, NULL);
    HANDLE t2 = CreateThread(NULL, 0, bg_worker, &bg_iters, 0, NULL);

    tl_stack[0] = &m_str_alloc;
    tl_stack[1] = &m_eft_tick;
    tl_stack_n = 2;
    FakeObj eft_obj = { &cls_eft, 128 };
    for (int i = 0; i < 5000; ++i) {
        OdtAlloc_TestFireAlloc(&eft_obj);
    }

    WaitForSingleObject(t1, INFINITE);
    WaitForSingleObject(t2, INFINITE);
    CloseHandle(t1);
    CloseHandle(t2);
    Sleep(20);

    if (OdtAlloc_Stop() != 0) {
        fprintf(stderr, "FAIL: Stop failed\n");
        return 1;
    }

    // Expected exact bytes:
    // Main: 5000 * 128 = 640000
    // Each BG: 10000 * 64 + 313 * 4096 = 640000 + 1282048 = 1922048
    // Total: 640000 + 2 * 1922048 = 4484096
    uint64_t expected_main = 5000ULL * 128ULL;
    uint64_t expected_bg_each = 10000ULL * 64ULL + 313ULL * 4096ULL;
    uint64_t expected_total = expected_main + 2ULL * expected_bg_each;
    if (g_main_bytes != expected_main || g_bg_bytes != 2ULL * expected_bg_each || g_total_bytes != expected_total) {
        fprintf(stderr, "FAIL: bytes mismatch main=%llu(exp %llu) bg=%llu(exp %llu) total=%llu(exp %llu)\n",
            (unsigned long long)g_main_bytes, (unsigned long long)expected_main,
            (unsigned long long)g_bg_bytes, (unsigned long long)(2ULL * expected_bg_each),
            (unsigned long long)g_total_bytes, (unsigned long long)expected_total);
        return 1;
    }

    char *json = NULL;
    if (OdtAlloc_BuildReportJson(10, 10, &json) != 0 || !json) {
        fprintf(stderr, "FAIL: BuildReportJson failed\n");
        return 1;
    }
    if (!strstr(json, "\"SuspiciousMod\"") || !strstr(json, "\"Assembly-CSharp\"") || !strstr(json, "\"System.Byte[]\"")) {
        fprintf(stderr, "FAIL: JSON missing expected keys: %s\n", json);
        OdtAlloc_FreeString(json);
        return 1;
    }

    // Verify byte-weighted stack estimate is within 1% of exact total_bytes
    uint64_t sum_est = 0;
    for (uint32_t i = 0; i < STACK_CAP; ++i) {
        if (g_stacks[i].used) sum_est += g_stacks[i].est_bytes;
    }
    double est_ratio = (double)sum_est / (double)expected_total;
    if (est_ratio < 0.99 || est_ratio > 1.01) {
        fprintf(stderr, "FAIL: stack est_bytes sum=%llu outside 1%% of expected_total=%llu (ratio=%.5f)\n",
            (unsigned long long)sum_est, (unsigned long long)expected_total, est_ratio);
        OdtAlloc_FreeString(json);
        return 1;
    }
    printf("JSON sample (len=%zu, est_ratio=%.5f):\n%.600s...\n", strlen(json), est_ratio, json);
    OdtAlloc_FreeString(json);

    // Run a 2nd session to verify clean reset, GetLastError preservation, method-free scrubbing, and in-flight rejection.
    if (OdtAlloc_Start(main_tid, 5000, 0, 1024, 1) != 0) {
        fprintf(stderr, "FAIL: 2nd Start failed\n");
        return 1;
    }

    // Test GetLastError preservation across active allocation callback (sampled + reentrant).
    FakeMethod *dyn_method = (FakeMethod *)malloc(sizeof(FakeMethod));
    if (!dyn_method) { fprintf(stderr, "FAIL: OOM\n"); return 1; }
    dyn_method->full_name = "Dynamic.Generated:Lambda";
    dyn_method->klass = &cls_mod;
    tl_stack[0] = dyn_method;
    tl_stack[1] = &m_eft_tick;
    tl_stack_n = 2;

    SetLastError(12345u);
    OdtAlloc_TestFireAlloc(&eft_obj);
    DWORD gle_after = GetLastError();
    if (gle_after != 12345u) {
        fprintf(stderr, "FAIL: GetLastError clobbered in active callback (got %lu, exp 12345)\n", (unsigned long)gle_after);
        free(dyn_method);
        return 1;
    }

    // Reentrant early-return path must also preserve GetLastError.
    TlsSetValue(g_tls_in_cb, (LPVOID)(uintptr_t)1);
    SetLastError(54321u);
    OdtAlloc_TestFireAlloc(&eft_obj);
    DWORD gle_reent = GetLastError();
    TlsSetValue(g_tls_in_cb, NULL);
    if (gle_reent != 54321u) {
        fprintf(stderr, "FAIL: GetLastError clobbered in reentrant early return (got %lu, exp 54321)\n", (unsigned long)gle_reent);
        free(dyn_method);
        return 1;
    }

    if (OdtAlloc_Stop() != 0 || g_total_bytes != 128 || g_total_count != 1) {
        fprintf(stderr, "FAIL: 2nd run mismatch bytes=%llu count=%llu\n",
            (unsigned long long)g_total_bytes, (unsigned long long)g_total_count);
        free(dyn_method);
        return 1;
    }

    // Simulate Mono freeing the DynamicMethod before report generation.
    g_test_method_free_cb(NULL, dyn_method);
    memset(dyn_method, 0xDD, sizeof(*dyn_method));
    free(dyn_method);

    // Verify BuildReportJson rejects in-flight callbacks with -5.
    InterlockedIncrement(&g_in_flight);
    char *rej_json = NULL;
    int32_t rej_rc = OdtAlloc_BuildReportJson(10, 10, &rej_json);
    InterlockedDecrement(&g_in_flight);
    if (rej_rc != -5 || rej_json != NULL) {
        fprintf(stderr, "FAIL: expected BuildReportJson rc=-5 when g_in_flight>0, got rc=%d\n", rej_rc);
        OdtAlloc_FreeString(rej_json);
        return 1;
    }

    // Now BuildReportJson must succeed and format the scrubbed frame safely as <freed-dynamic-method>.
    json = NULL;
    if (OdtAlloc_BuildReportJson(10, 10, &json) != 0 || !json) {
        fprintf(stderr, "FAIL: BuildReportJson after method_free failed\n");
        return 1;
    }
    if (!strstr(json, "<freed-dynamic-method>") || !strstr(json, "EFT.GameWorld:Update")) {
        fprintf(stderr, "FAIL: expected <freed-dynamic-method> and surviving caller in JSON: %s\n", json);
        OdtAlloc_FreeString(json);
        return 1;
    }
    OdtAlloc_FreeString(json);

    // Test 3rd session: deadline fuse with capture_stacks=0 stamps g_stop_qpc and deactivates.
    if (OdtAlloc_Start(main_tid, 5000, 4096, 1024, 0) != 0) {
        fprintf(stderr, "FAIL: 3rd Start failed\n");
        return 1;
    }
    g_deadline_qpc = qpc_now() - 1;
    for (int i = 0; i < 2050; ++i) {
        OdtAlloc_TestFireAlloc(&eft_obj);
    }
    if (OdtAlloc_IsActive() != 0 || InterlockedCompareExchange64(&g_stop_qpc, 0, 0) == 0) {
        fprintf(stderr, "FAIL: deadline fuse did not trip/stamp g_stop_qpc with capture_stacks=0 (active=%d, stop_qpc=%lld)\n",
            OdtAlloc_IsActive(), (long long)InterlockedCompareExchange64(&g_stop_qpc, 0, 0));
        return 1;
    }
    json = NULL;
    if (OdtAlloc_BuildReportJson(10, 10, &json) != 0 || !json) {
        fprintf(stderr, "FAIL: BuildReportJson after fuse trip failed\n");
        return 1;
    }
    OdtAlloc_FreeString(json);
    OdtAlloc_Stop();

    // Test 4th session: owners[256] overflow accumulates into explicit "<other>" bucket.
    if (OdtAlloc_Start(main_tid, 5000, 0, 1024, 1) != 0) {
        fprintf(stderr, "FAIL: 4th Start failed\n");
        return 1;
    }
    static FakeImage ov_imgs[260];
    static char ov_names[260][32];
    static FakeClass ov_clss[260];
    static FakeMethod ov_meths[260];
    for (int i = 0; i < 260; ++i) {
        snprintf(ov_names[i], sizeof(ov_names[i]), "ModAsm_%03d", i);
        ov_imgs[i].name = ov_names[i];
        ov_clss[i].ns = "Ns";
        ov_clss[i].name = "T";
        ov_clss[i].nesting = NULL;
        ov_clss[i].img = &ov_imgs[i];
        ov_meths[i].full_name = "Ns.T:Run";
        ov_meths[i].klass = &ov_clss[i];
        tl_stack[0] = &ov_meths[i];
        tl_stack_n = 1;
        FakeObj o = { &ov_clss[i], (i >= 255) ? 65536u : 64u };
        OdtAlloc_TestFireAlloc(&o);
    }
    if (OdtAlloc_Stop() != 0) {
        fprintf(stderr, "FAIL: 4th Stop failed\n");
        return 1;
    }
    json = NULL;
    if (OdtAlloc_BuildReportJson(10, 10, &json) != 0 || !json || !strstr(json, "\"<other>\"")) {
        fprintf(stderr, "FAIL: owners overflow did not emit \"<other>\" bucket\n");
        OdtAlloc_FreeString(json);
        return 1;
    }
    OdtAlloc_FreeString(json);

    printf("OK: all multi-threaded OdtAllocProf tests passed (exact total=%llu B, est_ratio=%.5f)\n",
        (unsigned long long)expected_total, est_ratio);
    return 0;
}
