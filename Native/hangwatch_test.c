// Standalone multi-threaded test harness for OdtHangWatch.c (compiles with -DODT_HANG_TEST).
#define ODT_HANG_TEST
#include "OdtHangWatch.c"

static volatile uint64_t g_test_sink = 0;

__attribute__((noinline)) static uint64_t inner_hitch_fn(DWORD ms) {
    Sleep(ms);
    g_test_sink += 1ULL;
    return g_test_sink;
}

__attribute__((noinline)) static uint64_t outer_hitch_fn(DWORD ms) {
    uint64_t v = inner_hitch_fn(ms);
    g_test_sink += v + 3ULL;
    return g_test_sink;
}

__attribute__((noinline)) static uint64_t inner_freeze_fn(DWORD ms) {
    Sleep(ms);
    g_test_sink += 5ULL;
    return g_test_sink;
}

__attribute__((noinline)) static uint64_t outer_freeze_fn(DWORD ms) {
    uint64_t v = inner_freeze_fn(ms);
    g_test_sink += v + 7ULL;
    return g_test_sink;
}

static volatile LONG g_bg_stop = 0;

__attribute__((noinline)) static uint64_t bg_render_sleep_fn(void) {
    Sleep(25);
    g_test_sink += 1ULL;
    return g_test_sink;
}

static DWORD WINAPI bg_render_worker(LPVOID arg) {
    (void)arg;
    while (InterlockedCompareExchange(&g_bg_stop, 0, 0) == 0) {
        bg_render_sleep_fn();
    }
    return 0;
}

typedef HRESULT (WINAPI *fn_SetThreadDescription_t)(HANDLE hThread, PCWSTR lpThreadDescription);

static int json_contains_ip_in_range(const char *json, uintptr_t lo, uintptr_t hi) {
    const char *p = json;
    while ((p = strstr(p, "\"ip\":\"0x")) != NULL) {
        p += 8;
        char *end = NULL;
        unsigned long long ip = strtoull(p, &end, 16);
        if (end != p && ip >= (unsigned long long)lo && ip < (unsigned long long)hi) {
            return 1;
        }
    }
    return 0;
}

// --- Lightweight JSON inspection helpers for test assertions ---
static int json_find_double(const char *json, const char *key, double *out) {
    char pat[128];
    snprintf(pat, sizeof(pat), "\"%s\":", key);
    const char *p = strstr(json, pat);
    if (!p) return 0;
    p += strlen(pat);
    char *end = NULL;
    double v = strtod(p, &end);
    if (end == p) return 0;
    *out = v;
    return 1;
}

static int json_find_u64(const char *json, const char *key, uint64_t *out) {
    char pat[128];
    snprintf(pat, sizeof(pat), "\"%s\":", key);
    const char *p = strstr(json, pat);
    if (!p) return 0;
    p += strlen(pat);
    char *end = NULL;
    unsigned long long v = strtoull(p, &end, 10);
    if (end == p) return 0;
    *out = (uint64_t)v;
    return 1;
}

static int json_validate_structure(const char *s) {
    if (!s || s[0] != '{') return 0;
    int depth_brace = 0;
    int depth_brack = 0;
    int in_str = 0;
    int esc = 0;
    size_t len = 0;
    for (const char *p = s; *p; ++p, ++len) {
        char c = *p;
        if (in_str) {
            if (esc) { esc = 0; }
            else if (c == '\\') { esc = 1; }
            else if (c == '\"') { in_str = 0; }
        } else {
            if (c == '\"') in_str = 1;
            else if (c == '{') depth_brace++;
            else if (c == '}') { depth_brace--; if (depth_brace < 0) return 0; }
            else if (c == '[') depth_brack++;
            else if (c == ']') { depth_brack--; if (depth_brack < 0) return 0; }
        }
    }
    if (in_str || depth_brace != 0 || depth_brack != 0 || len < 2u) return 0;
    return (s[len - 1u] == '}') ? 1 : 0;
}

static int count_substr(const char *hay, const char *needle) {
    int count = 0;
    size_t nlen = strlen(needle);
    const char *p = hay;
    while ((p = strstr(p, needle)) != NULL) {
        count++;
        p += nlen;
    }
    return count;
}

static int wait_for_pending(int min_count, int timeout_ms) {
    for (int elapsed = 0; elapsed < timeout_ms; elapsed += 10) {
        if (OdtHang_GetPendingEventCount() >= min_count) return 1;
        Sleep(10);
    }
    return (OdtHang_GetPendingEventCount() >= min_count) ? 1 : 0;
}

// Verify all "count":N occurrences inside the first thread's unique_stacks are descending.
static int verify_unique_stacks_sorted_desc(const char *json) {
    const char *us = strstr(json, "\"unique_stacks\":[");
    if (!us) return 0;
    const char *p = us + strlen("\"unique_stacks\":[");
    uint64_t prev = UINT64_MAX;
    int seen = 0;
    int depth = 1;
    int in_str = 0;
    int esc = 0;
    while (*p && depth > 0) {
        char c = *p;
        if (in_str) {
            if (esc) esc = 0;
            else if (c == '\\') esc = 1;
            else if (c == '\"') in_str = 0;
            p++;
            continue;
        }
        if (c == '\"') {
            if (depth == 2 && strncmp(p, "\"count\":", 8u) == 0) {
                char *end = NULL;
                unsigned long long cnt = strtoull(p + 8, &end, 10);
                if (end == p + 8) return 0;
                if ((uint64_t)cnt > prev) return 0;
                prev = (uint64_t)cnt;
                seen++;
                p = end;
                continue;
            }
            in_str = 1;
            p++;
            continue;
        }
        if (c == '[' || c == '{') depth++;
        else if (c == ']' || c == '}') depth--;
        p++;
    }
    return (seen >= 1) ? 1 : 0;
}

int main(void) {
    uint32_t main_tid = (uint32_t)GetCurrentThreadId();
    char *json = NULL;

    // -------------------------------------------------------------------------
    // Test 1: Normal steady heartbeats (every 20 ms for 400 ms) -> 0 hitches, 0 freezes
    // -------------------------------------------------------------------------
    printf("[Test 1] Steady heartbeats...\n");
    if (OdtHang_Start(main_tid, 150, 400, 40, 0, NULL) != 0) {
        fprintf(stderr, "FAIL[1]: OdtHang_Start failed\n");
        return 1;
    }
    for (int f = 1; f <= 20; ++f) {
        OdtHang_Heartbeat(f, 0, 0);
        Sleep(20);
    }
    OdtHang_Heartbeat(21, 0, 0);
    Sleep(30);

    if (OdtHang_GetPendingEventCount() != 0) {
        fprintf(stderr, "FAIL[1]: expected 0 pending events, got %d\n", OdtHang_GetPendingEventCount());
        return 1;
    }
    if (OdtHang_PollEventsJson(&json) != 0 || !json || !json_validate_structure(json)) {
        fprintf(stderr, "FAIL[1]: PollEventsJson invalid\n");
        return 1;
    }
    if (!strstr(json, "\"events\":[]") || !strstr(json, "\"total_hitches\":0") || !strstr(json, "\"total_freezes\":0")) {
        fprintf(stderr, "FAIL[1]: unexpected events in steady run: %s\n", json);
        OdtHang_FreeString(json);
        return 1;
    }
    OdtHang_FreeString(json);
    printf("  PASS[1]: 0 hitches, 0 freezes over 400 ms steady heartbeats\n");

    // -------------------------------------------------------------------------
    // Test 2: Suppress flag (suppress=1 for 350 ms with hitch_ms=150) -> 0 hitches
    // -------------------------------------------------------------------------
    printf("[Test 2] Suppress flag...\n");
    OdtHang_Heartbeat(100, 0, 1);
    Sleep(350);
    OdtHang_Heartbeat(101, 0, 0);
    Sleep(40);

    if (OdtHang_GetPendingEventCount() != 0) {
        fprintf(stderr, "FAIL[2]: expected 0 pending events under suppress, got %d\n",
            OdtHang_GetPendingEventCount());
        return 1;
    }
    if (OdtHang_PollEventsJson(&json) != 0 || !json || !strstr(json, "\"events\":[]")) {
        fprintf(stderr, "FAIL[2]: unexpected event emitted under suppress: %s\n", json ? json : "(null)");
        OdtHang_FreeString(json);
        return 1;
    }
    OdtHang_FreeString(json);
    printf("  PASS[2]: 0 hitches emitted while suppress=1 for 350 ms\n");

    // -------------------------------------------------------------------------
    // Test 3: Real light hitch (300 ms stall inside outer_hitch_fn -> inner_hitch_fn)
    // -------------------------------------------------------------------------
    printf("[Test 3] Real light hitch (300 ms stall)...\n");
    OdtHang_Heartbeat(200, 0, 0);
    outer_hitch_fn(300);
    OdtHang_Heartbeat(201, 0, 0);

    if (!wait_for_pending(1, 500)) {
        fprintf(stderr, "FAIL[3]: timed out waiting for hitch event\n");
        return 1;
    }
    if (OdtHang_PollEventsJson(&json) != 0 || !json || !json_validate_structure(json)) {
        fprintf(stderr, "FAIL[3]: PollEventsJson invalid\n");
        return 1;
    }
    double hitch_dur = 0.0;
    int frame_count = count_substr(json, "\"ip\":\"0x");
    int has_rva = (strstr(json, "\"rva\":\"0x") != NULL);
    int has_mod = (strstr(json, "\"module\":\"") != NULL);
    int has_test_exe = (strstr(json, "hangwatch_test.exe") != NULL);
    int has_inner = json_contains_ip_in_range(json, (uintptr_t)&inner_hitch_fn, (uintptr_t)&inner_hitch_fn + 0x100u);
    int has_outer = json_contains_ip_in_range(json, (uintptr_t)&outer_hitch_fn, (uintptr_t)&outer_hitch_fn + 0x100u);

    if (!strstr(json, "\"kind\":\"hitch\"") ||
        !strstr(json, "\"recovered\":true") ||
        !json_find_double(json, "duration_ms", &hitch_dur) ||
        hitch_dur < 200.0 ||
        frame_count < 2 ||
        !has_rva ||
        !has_mod ||
        !has_test_exe ||
        !has_inner ||
        !has_outer) {
        fprintf(stderr, "FAIL[3]: hitch event assertions failed (dur=%.2f, frames=%d, mod=%d, rva=%d, exe=%d, inner=%d, outer=%d)\nJSON: %s\n",
            hitch_dur, frame_count, has_mod, has_rva, has_test_exe, has_inner, has_outer, json);
        OdtHang_FreeString(json);
        return 1;
    }
    printf("  PASS[3]: hitch detected (duration_ms=%.2f, frames=%d, inner_hitch_fn+outer_hitch_fn unwound)\n",
        hitch_dur, frame_count);
    OdtHang_FreeString(json);

    // -------------------------------------------------------------------------
    // Test 4: Real freeze (freeze_ms=400, poll_ms=40, 700 ms stall + secondary threads)
    // -------------------------------------------------------------------------
    printf("[Test 4] Real freeze (700 ms stall, freeze_ms=400, poll_ms=40)...\n");
    InterlockedExchange(&g_bg_stop, 0);
    DWORD bg_tid = 0;
    HANDLE hBg = CreateThread(NULL, 0, bg_render_worker, NULL, 0, &bg_tid);
    HANDLE hGfx = CreateThread(NULL, 0, bg_render_worker, NULL, 0, NULL);
    if (!hBg || !hGfx) {
        fprintf(stderr, "FAIL[4]: CreateThread failed\n");
        return 1;
    }
    // Name hGfx via SetThreadDescription to exercise automatic Toolhelp32 discovery.
    int named_gfx = 0;
    HMODULE hK32 = GetModuleHandleW(L"kernel32.dll");
    if (hK32) {
        fn_SetThreadDescription_t pSetDesc =
            (fn_SetThreadDescription_t)(void *)GetProcAddress(hK32, "SetThreadDescription");
        if (pSetDesc && SUCCEEDED(pSetDesc(hGfx, L"UnityGfxDeviceWorker"))) {
            named_gfx = 1;
        }
    }
    if (OdtHang_RegisterThread((uint32_t)bg_tid, "render") != 0) {
        fprintf(stderr, "FAIL[4]: RegisterThread failed\n");
        return 1;
    }
    if (OdtHang_Start(main_tid, 150, 400, 40, 0, NULL) != 0) {
        fprintf(stderr, "FAIL[4]: OdtHang_Start failed\n");
        return 1;
    }

    OdtHang_Heartbeat(300, 0, 0);
    outer_freeze_fn(700);
    OdtHang_Heartbeat(301, 0, 0);

    if (!wait_for_pending(1, 500)) {
        fprintf(stderr, "FAIL[4]: timed out waiting for freeze event\n");
        return 1;
    }

    InterlockedExchange(&g_bg_stop, 1);
    WaitForSingleObject(hBg, 2000);
    WaitForSingleObject(hGfx, 2000);
    CloseHandle(hBg);
    CloseHandle(hGfx);

    if (OdtHang_PollEventsJson(&json) != 0 || !json || !json_validate_structure(json)) {
        fprintf(stderr, "FAIL[4]: PollEventsJson invalid\n");
        return 1;
    }
    double freeze_dur = 0.0;
    uint64_t sample_cnt = 0;
    int has_gfx_role = (!named_gfx) || (strstr(json, "\"role\":\"UnityGfxDeviceWorker\"") != NULL);
    if (!strstr(json, "\"kind\":\"freeze\"") ||
        !strstr(json, "\"recovered\":true") ||
        !json_find_double(json, "duration_ms", &freeze_dur) || freeze_dur < 600.0 ||
        !json_find_u64(json, "sample_count", &sample_cnt) || sample_cnt < 5u ||
        !strstr(json, "\"role\":\"main\"") ||
        !strstr(json, "\"role\":\"render\"") ||
        !has_gfx_role ||
        !verify_unique_stacks_sorted_desc(json)) {
        fprintf(stderr, "FAIL[4]: freeze assertions failed (dur=%.2f, samples=%llu, gfx=%d)\nJSON: %.1500s\n",
            freeze_dur, (unsigned long long)sample_cnt, has_gfx_role, json);
        OdtHang_FreeString(json);
        return 1;
    }
    OdtHang_FreeString(json);

    char *stats = NULL;
    if (OdtHang_GetStatsJson(&stats) != 0 || !stats || !json_validate_structure(stats)) {
        fprintf(stderr, "FAIL[4]: GetStatsJson invalid\n");
        return 1;
    }
    uint64_t suspend_max = 0;
    uint64_t tot_freezes = 0;
    if (!json_find_u64(stats, "suspend_us_max", &suspend_max) || suspend_max == 0u ||
        !json_find_u64(stats, "total_freezes", &tot_freezes) || tot_freezes < 1u) {
        fprintf(stderr, "FAIL[4]: stats assertions failed: %s\n", stats);
        OdtHang_FreeString(stats);
        return 1;
    }
    printf("  PASS[4]: freeze detected (duration_ms=%.2f, samples=%llu, suspend_us_max=%llu us, main+render+UnityGfxDeviceWorker captured)\n",
        freeze_dur, (unsigned long long)sample_cnt, (unsigned long long)suspend_max);
    OdtHang_FreeString(stats);

    // -------------------------------------------------------------------------
    // Test 5: Unrecovered dump (unrecovered_sec=1, 1300 ms stall)
    // -------------------------------------------------------------------------
    printf("[Test 5] Unrecovered hang native dump (unrecovered_sec=1, 1300 ms stall)...\n");
    char temp_base[MAX_PATH];
    char temp_dir[512];
    DWORD tlen = GetTempPathA((DWORD)sizeof(temp_base), temp_base);
    if (tlen == 0 || tlen >= sizeof(temp_base) - 40u) {
        fprintf(stderr, "FAIL[5]: GetTempPathA failed\n");
        return 1;
    }
    snprintf(temp_dir, sizeof(temp_dir), "%sodt_hangwatch_test_%lu",
        temp_base, (unsigned long)GetCurrentProcessId());
    CreateDirectoryA(temp_dir, NULL);

    if (OdtHang_Start(main_tid, 150, 300, 40, 1, temp_dir) != 0) {
        fprintf(stderr, "FAIL[5]: OdtHang_Start failed\n");
        return 1;
    }

    OdtHang_Heartbeat(400, 0, 0);
    outer_freeze_fn(1300);
    OdtHang_Heartbeat(401, 0, 0);

    if (!wait_for_pending(1, 500)) {
        fprintf(stderr, "FAIL[5]: timed out waiting for recovered freeze after unrecovered dump\n");
        return 1;
    }

    if (OdtHang_PollEventsJson(&json) != 0 || !json || !json_validate_structure(json)) {
        fprintf(stderr, "FAIL[5]: PollEventsJson invalid\n");
        return 1;
    }
    if (!strstr(json, "_hang_unrecovered") || !strstr(json, "hang_raw.json")) {
        fprintf(stderr, "FAIL[5]: event missing unrecovered_dump_path: %.1000s\n", json);
        OdtHang_FreeString(json);
        return 1;
    }
    OdtHang_FreeString(json);

    // Locate <temp_dir>\*_hang_unrecovered\hang_raw.json on disk and validate contents.
    char search_pat[600];
    snprintf(search_pat, sizeof(search_pat), "%s\\*_hang_unrecovered", temp_dir);
    WIN32_FIND_DATAA fd;
    HANDLE hFind = FindFirstFileA(search_pat, &fd);
    if (hFind == INVALID_HANDLE_VALUE) {
        fprintf(stderr, "FAIL[5]: no *_hang_unrecovered directory found in %s\n", temp_dir);
        return 1;
    }
    char sub_dir[800];
    char dump_file[900];
    snprintf(sub_dir, sizeof(sub_dir), "%s\\%s", temp_dir, fd.cFileName);
    snprintf(dump_file, sizeof(dump_file), "%s\\hang_raw.json", sub_dir);
    FindClose(hFind);

    FILE *fp = fopen(dump_file, "rb");
    if (!fp) {
        fprintf(stderr, "FAIL[5]: could not open %s\n", dump_file);
        return 1;
    }
    fseek(fp, 0, SEEK_END);
    long fsz = ftell(fp);
    fseek(fp, 0, SEEK_SET);
    if (fsz <= 0 || fsz > 4 * 1024 * 1024) {
        fclose(fp);
        fprintf(stderr, "FAIL[5]: invalid hang_raw.json size=%ld\n", fsz);
        return 1;
    }
    char *raw = (char *)malloc((size_t)fsz + 1u);
    if (!raw || fread(raw, 1u, (size_t)fsz, fp) != (size_t)fsz) {
        fclose(fp);
        free(raw);
        fprintf(stderr, "FAIL[5]: failed reading hang_raw.json\n");
        return 1;
    }
    raw[fsz] = '\0';
    fclose(fp);

    int raw_ok = json_validate_structure(raw) &&
                 strstr(raw, "\"kind\":\"freeze\"") != NULL &&
                 strstr(raw, "\"recovered\":false") != NULL &&
                 strstr(raw, "\"threads\":[") != NULL;
    if (!raw_ok) {
        fprintf(stderr, "FAIL[5]: hang_raw.json validation failed:\n%.1000s\n", raw);
        free(raw);
        return 1;
    }
    printf("  PASS[5]: native dump written (%ld bytes) to %s with recovered=false & valid threads JSON\n",
        fsz, dump_file);
    free(raw);

    // Clean up temporary directory.
    DeleteFileA(dump_file);
    RemoveDirectoryA(sub_dir);
    RemoveDirectoryA(temp_dir);

    // -------------------------------------------------------------------------
    // Test 6: OdtHang_QueryVramInfo (DXGI IDXGIAdapter3 local + non-local VRAM)
    // -------------------------------------------------------------------------
    printf("[Test 6] DXGI VRAM query...\n");
    uint64_t l_use = 0, l_bud = 0, nl_use = 0, nl_bud = 0;
    int32_t vrc1 = OdtHang_QueryVramInfo(&l_use, &l_bud, &nl_use, &nl_bud);
    int32_t vrc2 = OdtHang_QueryVramInfo(&l_use, &l_bud, &nl_use, &nl_bud);
    if (vrc1 != 0 || vrc2 != 0 || l_bud == 0u) {
        fprintf(stderr, "FAIL[6]: QueryVramInfo failed (rc1=%d, rc2=%d, budget=%llu)\n",
            vrc1, vrc2, (unsigned long long)l_bud);
        return 1;
    }
    printf("  PASS[6]: VRAM local=%.1f/%.1f MB, non-local=%.1f/%.1f MB (cached retry ok)\n",
        (double)l_use / (1024.0 * 1024.0), (double)l_bud / (1024.0 * 1024.0),
        (double)nl_use / (1024.0 * 1024.0), (double)nl_bud / (1024.0 * 1024.0));

    // -------------------------------------------------------------------------
    // Test 7: Clean OdtHang_Stop() and restart cycle
    // -------------------------------------------------------------------------
    printf("[Test 7] Stop and restart cycle...\n");
    if (OdtHang_Stop() != 0) {
        fprintf(stderr, "FAIL[7]: Stop failed\n");
        return 1;
    }
    if (OdtHang_GetStatsJson(&stats) != 0 || !stats || !strstr(stats, "\"running\":false")) {
        fprintf(stderr, "FAIL[7]: expected running=false after Stop: %s\n", stats ? stats : "(null)");
        OdtHang_FreeString(stats);
        return 1;
    }
    OdtHang_FreeString(stats);

    if (OdtHang_Start(main_tid, 150, 400, 40, 0, NULL) != 0) {
        fprintf(stderr, "FAIL[7]: Restart failed\n");
        return 1;
    }
    OdtHang_Heartbeat(1, 0, 0);
    Sleep(30);
    OdtHang_Heartbeat(2, 0, 0);

    if (OdtHang_GetStatsJson(&stats) != 0 || !stats ||
        !strstr(stats, "\"running\":true") ||
        !strstr(stats, "\"total_hitches\":0") ||
        !strstr(stats, "\"total_freezes\":0")) {
        fprintf(stderr, "FAIL[7]: unexpected stats after restart: %s\n", stats ? stats : "(null)");
        OdtHang_FreeString(stats);
        return 1;
    }
    OdtHang_FreeString(stats);

    if (OdtHang_Stop() != 0) {
        fprintf(stderr, "FAIL[7]: final Stop failed\n");
        return 1;
    }
    printf("  PASS[7]: Stop -> Restart -> Stop cycle clean with reset counters\n");

    // -------------------------------------------------------------------------
    // Test 8: Offline JIT RBP-chain & leaf JIT [rsp] fallback unit test
    // -------------------------------------------------------------------------
    printf("[Test 8] Offline JIT RBP-chain & leaf fallback...\n");
    {
        uint64_t fake_stack[32];
        memset(fake_stack, 0, sizeof(fake_stack));
        uint64_t base_rsp = 0x0000000010000000ULL;

        // Frame 0: RIP=0x12345670000, RBP = base_rsp + 0x20 (index 4)
        // [rbp+0] = base_rsp + 0x50 (index 10), [rbp+8] = 0x12345671000
        // Frame 1: RBP = base_rsp + 0x50 (index 10)
        // [rbp+0] = 0 (end), [rbp+8] = 0x12345672000
        fake_stack[4]  = base_rsp + 0x50ULL;
        fake_stack[5]  = 0x0000012345671000ULL;
        fake_stack[10] = 0ULL;
        fake_stack[11] = 0x0000012345672000ULL;

        CONTEXT fctx;
        memset(&fctx, 0, sizeof(fctx));
        fctx.Rip = 0x0000012345670000ULL;
        fctx.Rsp = base_rsp;
        fctx.Rbp = base_rsp + 0x20ULL;

        UnwoundStack u;
        unwind_offline(&fctx, (const uint8_t *)fake_stack, base_rsp, sizeof(fake_stack), &u);
        if (u.depth != 3u ||
            u.ips[0] != 0x0000012345670000ULL ||
            u.ips[1] != 0x0000012345671000ULL ||
            u.ips[2] != 0x0000012345672000ULL ||
            u.jit_mask != 0x7u ||
            u.mod_idx[0] != -1 || u.mod_idx[1] != -1 || u.mod_idx[2] != -1) {
            fprintf(stderr, "FAIL[8a]: JIT RBP chain unwind mismatch (depth=%u, mask=0x%x)\n",
                u.depth, u.jit_mask);
            return 1;
        }

        // Leaf JIT frame 0 fallback (RBP outside copied stack, caller at [rsp]).
        fake_stack[0] = 0x0000012345673000ULL;
        fctx.Rip = 0x0000012345670100ULL;
        fctx.Rsp = base_rsp;
        fctx.Rbp = 0x0000000000000000ULL;
        unwind_offline(&fctx, (const uint8_t *)fake_stack, base_rsp, sizeof(fake_stack), &u);
        if (u.depth != 2u ||
            u.ips[0] != 0x0000012345670100ULL ||
            u.ips[1] != 0x0000012345673000ULL ||
            u.jit_mask != 0x3u) {
            fprintf(stderr, "FAIL[8b]: leaf JIT [rsp] fallback mismatch (depth=%u, mask=0x%x)\n",
                u.depth, u.jit_mask);
            return 1;
        }
        // Reject RBP below current frame RSP (even when RBP >= stack_rsp).
        // Frame 0: RBP = base_rsp + 0x50 (valid), saves next RBP = base_rsp + 0x20 (< new RSP = base_rsp + 0x60)
        // Frame 1 must stop at depth 2 instead of unwinding backwards into frame 0's region.
        fake_stack[4]  = base_rsp + 0x80ULL;
        fake_stack[5]  = 0x0000012345679000ULL;
        fake_stack[10] = base_rsp + 0x20ULL; // regresses below RSP=base_rsp+0x60!
        fake_stack[11] = 0x0000012345674000ULL;
        fctx.Rip = 0x0000012345670200ULL;
        fctx.Rsp = base_rsp;
        fctx.Rbp = base_rsp + 0x50ULL;
        unwind_offline(&fctx, (const uint8_t *)fake_stack, base_rsp, sizeof(fake_stack), &u);
        if (u.depth != 2u ||
            u.ips[0] != 0x0000012345670200ULL ||
            u.ips[1] != 0x0000012345674000ULL) {
            fprintf(stderr, "FAIL[8c]: RBP below current RSP was not rejected (depth=%u)\n", u.depth);
            return 1;
        }
    }
    printf("  PASS[8]: JIT RBP chain (3 frames) + leaf fallback + RBP<RSP rejection verified\n");

    // -------------------------------------------------------------------------
    // Test 9: g_mods cache eviction at 512 capacity + reset on OdtHang_Start + epilog bare-jmp guard
    // -------------------------------------------------------------------------
    printf("[Test 9] Module cache eviction/reset & epilog bare-jmp guard...\n");
    {
        // Fill g_mods with 512 synthetic entries (all used_bit=0 except slot 0),
        // then resolve a real IP in hangwatch_test.exe and verify it evicts cleanly.
        AcquireSRWLockExclusive(&g_mod_lock);
        for (uint32_t i = 0; i < MOD_CACHE_CAP; ++i) {
            g_mods[i].base = 0x0000000100000000ULL + ((uint64_t)i << 20);
            g_mods[i].end  = g_mods[i].base + 0x10000ULL;
            g_mods[i].used_bit = (i == 0u) ? 1 : 0;
            snprintf(g_mods[i].basename, sizeof(g_mods[i].basename), "fake_%u.dll", i);
        }
        g_mod_count = MOD_CACHE_CAP;
        g_mod_evict_next = 0;
        ReleaseSRWLockExclusive(&g_mod_lock);

        uint64_t real_ip = (uint64_t)(uintptr_t)&inner_hitch_fn;
        int16_t midx = resolve_module_for_ip(real_ip, real_ip);
        if (midx < 0 || midx == 0) {
            fprintf(stderr, "FAIL[9a]: expected clock eviction into non-zero slot, got midx=%d\n", (int)midx);
            return 1;
        }
        if (strcmp(g_mods[0].basename, "fake_0.dll") != 0 ||
            strstr(g_mods[midx].basename, "hangwatch_test.exe") == NULL) {
            fprintf(stderr, "FAIL[9a]: unexpected slot contents slot0=%s slot%d=%s\n",
                g_mods[0].basename, (int)midx, g_mods[midx].basename);
            return 1;
        }

        // OdtHang_Start must clear g_mod_count back to 0.
        if (OdtHang_Start(main_tid, 150, 400, 40, 0, NULL) != 0) {
            fprintf(stderr, "FAIL[9b]: Start failed\n");
            return 1;
        }
        AcquireSRWLockShared(&g_mod_lock);
        uint32_t after_start_cnt = g_mod_count;
        ReleaseSRWLockShared(&g_mod_lock);
        OdtHang_Stop();
        if (after_start_cnt != 0u) {
            fprintf(stderr, "FAIL[9b]: g_mod_count not cleared on Start (got %u)\n", after_start_cnt);
            return 1;
        }

        // Epilog guard: bare E9 jmp (p == 0) must NOT match as tail call,
        // whereas add rsp, 0x28; jmp rel32 (p > 0) MUST match.
        uint8_t bare_jmp_code[16];
        memset(bare_jmp_code, 0x90, sizeof(bare_jmp_code));
        bare_jmp_code[0] = 0xE9u;
        int32_t rel = 0x1000;
        memcpy(bare_jmp_code + 1, &rel, 4u);

        uint8_t epilog_jmp_code[16];
        memset(epilog_jmp_code, 0x90, sizeof(epilog_jmp_code));
        epilog_jmp_code[0] = 0x48u; epilog_jmp_code[1] = 0x83u;
        epilog_jmp_code[2] = 0xC4u; epilog_jmp_code[3] = 0x28u; // add rsp, 0x28
        epilog_jmp_code[4] = 0xE9u;
        memcpy(epilog_jmp_code + 5, &rel, 4u);

        uint64_t fake_stack[16];
        memset(fake_stack, 0, sizeof(fake_stack));
        uint64_t base_rsp = 0x0000000020000000ULL;
        fake_stack[0] = 0x000001234567AAAAULL;
        fake_stack[5] = 0x000001234567BBBBULL; // base_rsp + 0x28

        uint64_t regs1[16];
        memset(regs1, 0, sizeof(regs1));
        regs1[ODT_REG_RSP] = base_rsp;
        uint64_t next_rip = 0;
        uint64_t bare_rip = (uint64_t)(uintptr_t)bare_jmp_code;
        if (try_unwind_epilog_frame0(bare_rip, bare_rip, bare_rip + 16ULL, regs1,
                (const uint8_t *)fake_stack, base_rsp, sizeof(fake_stack), &next_rip) != 0) {
            fprintf(stderr, "FAIL[9c]: bare E9 jmp with p==0 matched as epilog tail call\n");
            return 1;
        }

        uint64_t regs2[16];
        memset(regs2, 0, sizeof(regs2));
        regs2[ODT_REG_RSP] = base_rsp;
        uint64_t ep_rip = (uint64_t)(uintptr_t)epilog_jmp_code;
        if (try_unwind_epilog_frame0(ep_rip, ep_rip, ep_rip + 16ULL, regs2,
                (const uint8_t *)fake_stack, base_rsp, sizeof(fake_stack), &next_rip) == 0 ||
            next_rip != 0x000001234567BBBBULL ||
            regs2[ODT_REG_RSP] != base_rsp + 0x30ULL) {
            fprintf(stderr, "FAIL[9d]: epilog add rsp + E9 tail call did not match (next=0x%llx, rsp=0x%llx)\n",
                (unsigned long long)next_rip, (unsigned long long)regs2[ODT_REG_RSP]);
            return 1;
        }
    }
    printf("  PASS[9]: clock LRU module cache eviction, Start reset, and epilog bare-jmp guard verified\n");

    // -------------------------------------------------------------------------
    // Test 10: Sustained low-FPS burst + Job.Worker auto-discovery
    // -------------------------------------------------------------------------
    printf("[Test 10] Sustained low-FPS burst + Job.Worker thread capture...\n");
    {
        InterlockedExchange(&g_bg_stop, 0);
        HANDLE hJob = CreateThread(NULL, 0, bg_render_worker, NULL, 0, NULL);
        int named_job = 0;
        HMODULE hK32 = GetModuleHandleW(L"kernel32.dll");
        if (hJob && hK32) {
            fn_SetThreadDescription_t pSetDesc =
                (fn_SetThreadDescription_t)(void *)GetProcAddress(hK32, "SetThreadDescription");
            if (pSetDesc && SUCCEEDED(pSetDesc(hJob, L"Job.Worker 0"))) {
                named_job = 1;
            }
        }

        OdtHang_ConfigureLowFps(40u, 220u, 5u, 8u, 25u);
        OdtHang_SetLowFpsArmed(1);
        if (OdtHang_Start(main_tid, 500, 2000, 40, 0, NULL) != 0) {
            fprintf(stderr, "FAIL[10]: OdtHang_Start failed\n");
            return 1;
        }

        // Simulate sustained ~15 FPS (65 ms/frame for ~1 s -> well below 500 ms hitch threshold, triggers burst).
        for (int f = 1; f <= 16; ++f) {
            OdtHang_Heartbeat(f, 0, 0);
            Sleep(65);
        }
        OdtHang_Heartbeat(17, 0, 0);

        int got = wait_for_pending(1, 1500);
        InterlockedExchange(&g_bg_stop, 1);
        if (hJob) {
            WaitForSingleObject(hJob, 2000);
            CloseHandle(hJob);
        }
        if (!got) {
            fprintf(stderr, "FAIL[10]: timed out waiting for low_fps_burst event\n");
            OdtHang_Stop();
            return 1;
        }
        if (OdtHang_PollEventsJson(&json) != 0 || !json || !json_validate_structure(json)) {
            fprintf(stderr, "FAIL[10]: PollEventsJson invalid\n");
            OdtHang_Stop();
            return 1;
        }
        uint64_t bsamples = 0;
        uint64_t tbursts = 0;
        int has_job_role = (!named_job) || (strstr(json, "\"role\":\"Job.Worker 0\"") != NULL);
        if (!strstr(json, "\"kind\":\"low_fps_burst\"") ||
            !json_find_u64(json, "sample_count", &bsamples) || bsamples < 8u ||
            !json_find_u64(json, "total_bursts", &tbursts) || tbursts < 1u ||
            !strstr(json, "\"role\":\"main\"") ||
            !has_job_role) {
            fprintf(stderr, "FAIL[10]: low_fps_burst assertions failed (samples=%llu, bursts=%llu, job=%d)\nJSON: %.1200s\n",
                (unsigned long long)bsamples, (unsigned long long)tbursts, has_job_role, json);
            OdtHang_FreeString(json);
            OdtHang_Stop();
            return 1;
        }
        printf("  PASS[10]: sustained low_fps_burst captured (samples=%llu, main+Job.Worker 0 captured)\n",
            (unsigned long long)bsamples);
        OdtHang_FreeString(json);

        // Test 11: On-demand manual burst + busy rejection while active
        printf("[Test 11] On-demand OdtHang_TriggerBurst + busy guard...\n");
        OdtHang_ConfigureLowFps(0u, 3000u, 30u, 16u, 40u); // disable auto trigger
        if (OdtHang_TriggerBurst(8u, 35u) != 0) {
            fprintf(stderr, "FAIL[11]: OdtHang_TriggerBurst failed\n");
            OdtHang_Stop();
            return 1;
        }
        // Wait briefly so watchdog enters WATCH_BURST, then confirm second trigger returns 1 (already in progress).
        Sleep(30);
        int32_t busy_rc = OdtHang_TriggerBurst(6u, 25u);
        if (busy_rc != 1) {
            fprintf(stderr, "FAIL[11]: expected busy rc=1 while burst active, got %d\n", busy_rc);
            OdtHang_Stop();
            return 1;
        }
        for (int f = 100; f < 140; ++f) {
            OdtHang_Heartbeat(f, 0, 0);
            Sleep(15);
            if (OdtHang_GetPendingEventCount() > 0) break;
        }
        if (!wait_for_pending(1, 1200)) {
            fprintf(stderr, "FAIL[11]: timed out waiting for manual burst\n");
            OdtHang_Stop();
            return 1;
        }
        if (OdtHang_PollEventsJson(&json) != 0 || !json || !strstr(json, "\"kind\":\"low_fps_burst\"")) {
            fprintf(stderr, "FAIL[11]: manual burst event missing: %.800s\n", json ? json : "(null)");
            OdtHang_FreeString(json);
            OdtHang_Stop();
            return 1;
        }
        OdtHang_FreeString(json);
        OdtHang_Stop();
        printf("  PASS[11]: manual OdtHang_TriggerBurst completed cleanly and rejected overlapping trigger\n");

        // Test 11b: Discrete hitch/freeze must NOT poison low-FPS streak into a false low_fps_burst
        printf("[Test 11b] Discrete stall does not trigger false low_fps_burst...\n");
        OdtHang_ConfigureLowFps(40u, 220u, 1u, 6u, 25u);
        OdtHang_SetLowFpsArmed(1);
        if (OdtHang_Start(main_tid, 250, 2000, 40, 0, NULL) != 0) {
            fprintf(stderr, "FAIL[11b]: OdtHang_Start failed\n");
            return 1;
        }
        OdtHang_Heartbeat(1, 0, 0);
        Sleep(320); // single discrete hitch (> 250 ms)
        OdtHang_Heartbeat(2, 0, 0);
        // Three 60 ms frames (< 220 ms sustain on their own): must NOT trigger a burst by inheriting the 320 ms hitch!
        for (int f = 3; f <= 5; ++f) {
            Sleep(55);
            OdtHang_Heartbeat(f, 0, 0);
        }
        for (int f = 6; f <= 12; ++f) {
            Sleep(12);
            OdtHang_Heartbeat(f, 0, 0);
        }
        Sleep(80);
        if (OdtHang_PollEventsJson(&json) != 0 || !json) {
            fprintf(stderr, "FAIL[11b]: PollEventsJson failed\n");
            OdtHang_Stop();
            return 1;
        }
        uint64_t false_bursts = 99;
        if (!json_find_u64(json, "total_bursts", &false_bursts) || false_bursts != 0u) {
            fprintf(stderr, "FAIL[11b]: expected 0 false bursts after discrete hitch, got %llu\nJSON: %.800s\n",
                (unsigned long long)false_bursts, json);
            OdtHang_FreeString(json);
            OdtHang_Stop();
            return 1;
        }
        OdtHang_FreeString(json);
        OdtHang_Stop();
        printf("  PASS[11b]: discrete stall reset low-FPS streak (0 false bursts)\n");
    }

    // -------------------------------------------------------------------------
    // Test 12: Dynamic NVML GPU telemetry (OdtHang_QueryGpuInfo)
    // -------------------------------------------------------------------------
    printf("[Test 12] Dynamic NVML GPU query (OdtHang_QueryGpuInfo)...\n");
    {
        OdtGpuInfo gpu;
        int32_t grc = OdtHang_QueryGpuInfo(&gpu);
        if (grc == 0) {
            if (gpu.flags == 0u || ((gpu.flags & ODT_GPU_FLAG_GFX_CLK) && gpu.gpu_clock_mhz == 0u)) {
                fprintf(stderr, "FAIL[12]: NVML returned 0 but empty flags/clock (flags=0x%x, clk=%u)\n",
                    gpu.flags, gpu.gpu_clock_mhz);
                return 1;
            }
            printf("  PASS[12]: NVML ok (util=%u%%, mem=%u%%, gfx=%u MHz, mem_clk=%u MHz, temp=%u C, power=%.1f W, throttle=0x%llx, flags=0x%x)\n",
                gpu.gpu_util_pct, gpu.mem_util_pct, gpu.gpu_clock_mhz, gpu.mem_clock_mhz,
                gpu.temp_c, (double)gpu.power_mw / 1000.0, (unsigned long long)gpu.throttle_reasons, gpu.flags);
        } else if (grc == -2) {
            printf("  PASS[12]: NVML not installed/non-NVIDIA (graceful rc=-2)\n");
        } else {
            fprintf(stderr, "FAIL[12]: unexpected OdtHang_QueryGpuInfo rc=%d\n", grc);
            return 1;
        }
    }

    printf("OK: all OdtHangWatch tests passed!\n");
    return 0;
}
