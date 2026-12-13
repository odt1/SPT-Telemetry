// hangwatch_crash.c - Included by OdtHangWatch.c.
// Universal 3-layer Windows & Wine/Proton Crash Watchdog + File-Backed Memory-Mapped Black Box.
//
// Invariants:
// - NEVER installs a first-chance VEH (Mono uses first-chance 0xC0000005 for managed NREs).
// - Uses ONLY chained SetUnhandledExceptionFilter (re-chained after Unity/Mono init).
//   NEVER installs VEH or VCH because Mono's VEH catches managed NullReferenceException
//   signals and returns EXCEPTION_CONTINUE_EXECUTION, which triggers VCH on handled NREs.
// - Zero malloc, zero Mono calls, zero loader-lock APIs inside the crash handler path.
// - Strictly standard Win32 APIs (100% Wine/Proton compatible; zero msvcrt.dll imports).

#ifndef ODT_HANGWATCH_CRASH_INCLUDED
#define ODT_HANGWATCH_CRASH_INCLUDED

#define ODT_BB_MAGIC         0x4254444Fu /* 'ODTB' */
#define ODT_BB_VERSION       2u
#define ODT_BB_LOG_SLOTS     128u
#define ODT_BB_LOG_LEN       192u
#define ODT_CRASH_MOD_CAP    384u
#define ODT_CRASH_JSON_CAP   (160u * 1024u)

typedef struct OdtBlackBox {
    uint32_t      magic;
    uint32_t      version;
    uint32_t      pid;
    volatile LONG clean_exit;
    char          start_utc[48];
    char          wine_proton[128];
    char          phase[64];
    char          active_plugin[128];
    char          screen_type[64];
    volatile LONG in_raid;
    volatile LONG is_loading;
    volatile LONG last_frame;
    volatile LONGLONG last_qpc;
    float         ram_mb;
    float         mono_mb;
    float         vram_local_mb;
    float         vram_nonlocal_mb;
    volatile LONG log_seq;
    char          logs[ODT_BB_LOG_SLOTS][ODT_BB_LOG_LEN];
} OdtBlackBox;

typedef struct CrashModEntry {
    uint64_t base;
    uint32_t image_size;
    uint32_t timestamp;
    uint8_t  pdb_guid[16];
    uint32_t pdb_age;
    uint8_t  has_pdb;
    char     name[MOD_NAME_LEN];
} CrashModEntry;

typedef const char *(CDECL *fn_wine_get_version_t)(void);
typedef void (CDECL *fn_wine_get_host_version_t)(const char **sysname, const char **release);

static volatile LONG g_crash_inited      = 0;
static volatile LONG g_crash_in_progress = 0;
static volatile LONG g_crash_disabled    = 0;
static WCHAR         g_crash_cap_dir[CAPTURES_DIR_LEN];
static WCHAR         g_crash_bb_path[DUMP_PATH_LEN];
static HANDLE        g_bb_file           = INVALID_HANDLE_VALUE;
static HANDLE        g_bb_mapping        = NULL;
static OdtBlackBox  *g_bb_view           = NULL;
static LPTOP_LEVEL_EXCEPTION_FILTER g_prev_uef = NULL;
static char          g_wine_info[128];

static SRWLOCK       g_crash_mod_lock    = SRWLOCK_INIT;
static CrashModEntry g_crash_mods[ODT_CRASH_MOD_CAP];
static volatile LONG g_crash_mod_count   = 0;

// Static preallocated crash-path buffers (zero malloc on crash)
static uint8_t       g_crash_stack_buf[STACK_COPY_BYTES];
static UnwoundStack  g_crash_unwound;
static char          g_crash_json_buf[ODT_CRASH_JSON_CAP];

static const char *exception_code_name(DWORD code) {
    switch (code) {
        case EXCEPTION_ACCESS_VIOLATION:         return "EXCEPTION_ACCESS_VIOLATION";
        case EXCEPTION_IN_PAGE_ERROR:            return "EXCEPTION_IN_PAGE_ERROR";
        case EXCEPTION_ILLEGAL_INSTRUCTION:      return "EXCEPTION_ILLEGAL_INSTRUCTION";
        case EXCEPTION_STACK_OVERFLOW:           return "EXCEPTION_STACK_OVERFLOW";
        case EXCEPTION_INT_DIVIDE_BY_ZERO:       return "EXCEPTION_INT_DIVIDE_BY_ZERO";
        case EXCEPTION_FLT_DIVIDE_BY_ZERO:       return "EXCEPTION_FLT_DIVIDE_BY_ZERO";
        case EXCEPTION_PRIV_INSTRUCTION:         return "EXCEPTION_PRIV_INSTRUCTION";
        case EXCEPTION_ARRAY_BOUNDS_EXCEEDED:    return "EXCEPTION_ARRAY_BOUNDS_EXCEEDED";
        case 0xC0000409u:                        return "STATUS_STACK_BUFFER_OVERRUN";
        case 0xC0000374u:                        return "STATUS_HEAP_CORRUPTION";
        case 0xE0434352u:                        return "CLR_MANAGED_EXCEPTION";
        default:                                 return "NATIVE_EXCEPTION";
    }
}

static void detect_wine_proton(char *out_buf, size_t cap) {
    out_buf[0] = '\0';
    HMODULE hNt = GetModuleHandleW(L"ntdll.dll");
    if (!hNt) return;
    fn_wine_get_version_t pVer = (fn_wine_get_version_t)(void *)GetProcAddress(hNt, "wine_get_version");
    if (!pVer) return;
    const char *wver = pVer();
    const char *sysn = NULL;
    const char *rel = NULL;
    fn_wine_get_host_version_t pHost = (fn_wine_get_host_version_t)(void *)GetProcAddress(hNt, "wine_get_host_version");
    if (pHost) pHost(&sysn, &rel);

    char proton[64];
    proton[0] = '\0';
    DWORD n = GetEnvironmentVariableA("STEAM_COMPAT_TOOL_PATHS", proton, (DWORD)sizeof(proton));
    int has_proton = (n > 0u) ? 1 : 0;
    if (!has_proton) {
        char tmp[16];
        if (GetEnvironmentVariableA("PROTON_VERSION", tmp, (DWORD)sizeof(tmp)) > 0u) has_proton = 1;
    }

    if (sysn && rel) {
        snprintf(out_buf, cap, "%sWine %s (%s %s)", has_proton ? "Proton / " : "", wver ? wver : "?", sysn, rel);
    } else {
        snprintf(out_buf, cap, "%sWine %s", has_proton ? "Proton / " : "", wver ? wver : "?");
    }
    out_buf[cap - 1u] = '\0';
}

static void format_utc_now(char *buf, size_t cap) {
    SYSTEMTIME st;
    GetSystemTime(&st);
    snprintf(buf, cap, "%04u-%02u-%02uT%02u:%02u:%02u.%03uZ",
        (unsigned)(st.wYear % 10000u), (unsigned)(st.wMonth % 100u), (unsigned)(st.wDay % 100u),
        (unsigned)(st.wHour % 100u), (unsigned)(st.wMinute % 100u), (unsigned)(st.wSecond % 100u),
        (unsigned)(st.wMilliseconds % 1000u));
}

static void extract_pe_rsds(uint64_t mod_base, CrashModEntry *entry) {
    IMAGE_DOS_HEADER dos;
    if (!safe_read_proc_mem(mod_base, &dos, sizeof(dos)) || dos.e_magic != IMAGE_DOS_SIGNATURE) return;
    if (dos.e_lfanew <= 0 || dos.e_lfanew >= 0x10000) return;

    IMAGE_NT_HEADERS64 nt;
    if (!safe_read_proc_mem(mod_base + (uint64_t)(uint32_t)dos.e_lfanew, &nt, sizeof(nt)) ||
        nt.Signature != IMAGE_NT_SIGNATURE) return;

    entry->image_size = nt.OptionalHeader.SizeOfImage;
    entry->timestamp  = nt.FileHeader.TimeDateStamp;

    if (nt.OptionalHeader.NumberOfRvaAndSizes <= IMAGE_DIRECTORY_ENTRY_DEBUG) return;
    IMAGE_DATA_DIRECTORY dbgDir = nt.OptionalHeader.DataDirectory[IMAGE_DIRECTORY_ENTRY_DEBUG];
    if (dbgDir.VirtualAddress == 0u || dbgDir.Size < sizeof(IMAGE_DEBUG_DIRECTORY)) return;

    uint32_t count = dbgDir.Size / (uint32_t)sizeof(IMAGE_DEBUG_DIRECTORY);
    if (count > 8u) count = 8u;
    for (uint32_t i = 0; i < count; ++i) {
        IMAGE_DEBUG_DIRECTORY dd;
        if (!safe_read_proc_mem(mod_base + (uint64_t)dbgDir.VirtualAddress + (uint64_t)i * sizeof(dd), &dd, sizeof(dd)))
            break;
        if (dd.Type == IMAGE_DEBUG_TYPE_CODEVIEW && dd.AddressOfRawData != 0u && dd.SizeOfData >= 24u) {
            uint8_t cv[24];
            if (safe_read_proc_mem(mod_base + (uint64_t)dd.AddressOfRawData, cv, sizeof(cv))) {
                if (cv[0] == 'R' && cv[1] == 'S' && cv[2] == 'D' && cv[3] == 'S') {
                    memcpy(entry->pdb_guid, cv + 4, 16u);
                    memcpy(&entry->pdb_age, cv + 20, 4u);
                    entry->has_pdb = 1;
                    break;
                }
            }
        }
    }
}

ODT_EXPORT void OdtCrash_RefreshModules(void) {
    HANDLE snap = CreateToolhelp32Snapshot(TH32CS_SNAPMODULE | TH32CS_SNAPMODULE32, GetCurrentProcessId());
    if (snap == INVALID_HANDLE_VALUE) return;

    MODULEENTRY32W me;
    me.dwSize = sizeof(me);
    uint32_t n = 0;

    AcquireSRWLockExclusive(&g_crash_mod_lock);
    if (Module32FirstW(snap, &me)) {
        do {
            if (n >= ODT_CRASH_MOD_CAP) break;
            CrashModEntry *e = &g_crash_mods[n];
            memset(e, 0, sizeof(*e));
            e->base = (uint64_t)(uintptr_t)me.modBaseAddr;
            e->image_size = (uint32_t)me.modBaseSize;
            WideCharToMultiByte(CP_UTF8, 0, me.szModule, -1, e->name, (int)sizeof(e->name), NULL, NULL);
            e->name[sizeof(e->name) - 1u] = '\0';
            extract_pe_rsds(e->base, e);
            n += 1u;
        } while (Module32NextW(snap, &me));
    }
    InterlockedExchange(&g_crash_mod_count, (LONG)n);
    ReleaseSRWLockExclusive(&g_crash_mod_lock);
    CloseHandle(snap);
}

static int find_crash_mod_lockless(uint64_t ip, const char **out_name, uint64_t *out_rva) {
    LONG cnt = InterlockedCompareExchange(&g_crash_mod_count, 0, 0);
    if (cnt <= 0) return 0;
    if ((uint32_t)cnt > ODT_CRASH_MOD_CAP) cnt = (LONG)ODT_CRASH_MOD_CAP;
    for (LONG i = 0; i < cnt; ++i) {
        uint64_t b = g_crash_mods[i].base;
        uint64_t end = b + (uint64_t)g_crash_mods[i].image_size;
        if (ip >= b && ip < end) {
            *out_name = g_crash_mods[i].name;
            *out_rva  = ip - b;
            return 1;
        }
    }
    return 0;
}

static void write_crash_raw_json_to_file(const EXCEPTION_POINTERS *ep, const WCHAR *out_file_path) {
    if (!ep || !ep->ExceptionRecord || !ep->ContextRecord || !out_file_path) return;

    const EXCEPTION_RECORD *er = ep->ExceptionRecord;
    const CONTEXT *ctx = ep->ContextRecord;
    HANDLE hSelf = GetCurrentProcess();

    // 1. Copy stack slice safely (zero malloc)
    uint64_t rsp = ctx->Rsp;
    size_t stack_len = 0;
    if (is_canonical_user_addr(rsp)) {
        SIZE_T nr = 0;
        if (ReadProcessMemory(hSelf, (LPCVOID)(uintptr_t)rsp, g_crash_stack_buf, sizeof(g_crash_stack_buf), &nr) && nr > 0) {
            stack_len = (size_t)nr;
        } else {
            size_t off = 0;
            while (off < sizeof(g_crash_stack_buf)) {
                uint64_t a = rsp + (uint64_t)off;
                size_t rem = 4096u - (size_t)(a & 4095ULL);
                size_t chunk = sizeof(g_crash_stack_buf) - off;
                if (chunk > rem) chunk = rem;
                SIZE_T got = 0;
                if (!ReadProcessMemory(hSelf, (LPCVOID)(uintptr_t)a, g_crash_stack_buf + off, chunk, &got)) {
                    if (got > 0 && got <= chunk) off += (size_t)got;
                    break;
                }
                off += (size_t)got;
                if (got < chunk) break;
            }
            stack_len = off;
        }
    }

    // 2. Unwind x64 stack using OdtHangWatch's proven unwinder
    unwind_offline(ctx, g_crash_stack_buf, rsp, stack_len, &g_crash_unwound);

    // 3. Classify RIP region & safely copy up to 64 code bytes around RIP
    uint8_t rip_bytes[64];
    size_t rip_bytes_len = 0;
    int rip_code_off = 0;
    const char *rip_region = "unmapped";
    if (is_canonical_user_addr(ctx->Rip)) {
        const char *mname = NULL;
        uint64_t mrva = 0;
        if (find_crash_mod_lockless(ctx->Rip, &mname, &mrva)) {
            rip_region = "pe_module";
        } else {
            MEMORY_BASIC_INFORMATION mbi;
            memset(&mbi, 0, sizeof(mbi));
            if (VirtualQuery((LPCVOID)(uintptr_t)ctx->Rip, &mbi, sizeof(mbi)) != 0 && mbi.State == MEM_COMMIT) {
                rip_region = (mbi.Type == MEM_IMAGE) ? "pe_module" : "jit_or_cave";
            }
        }
        uint64_t start_addr = (ctx->Rip >= 32ULL) ? (ctx->Rip - 32ULL) : ctx->Rip;
        rip_code_off = (int)(ctx->Rip - start_addr);
        if (safe_read_proc_mem(start_addr, rip_bytes, sizeof(rip_bytes))) {
            rip_bytes_len = sizeof(rip_bytes);
        } else if (safe_read_proc_mem(ctx->Rip, rip_bytes, 32u)) {
            rip_code_off = 0;
            rip_bytes_len = 32u;
        }
    }

    // 4. Stream JSON directly via OdtHangWatch's zero-malloc buffered file JsonWriter
    HANDLE hf = CreateFileW(out_file_path, GENERIC_WRITE, FILE_SHARE_READ, NULL, CREATE_ALWAYS, FILE_ATTRIBUTE_NORMAL, NULL);
    if (hf == INVALID_HANDLE_VALUE) return;

    JsonWriter jw;
    jw_init_file(&jw, hf, g_crash_json_buf, sizeof(g_crash_json_buf));

    char utc[48];
    format_utc_now(utc, sizeof(utc));

    DWORD code = er->ExceptionCode;
    uint64_t fault_addr = (er->NumberParameters >= 2u) ? (uint64_t)er->ExceptionInformation[1] : 0ULL;
    const char *access_kind = "unknown";
    if (code == EXCEPTION_ACCESS_VIOLATION && er->NumberParameters >= 1u) {
        ULONG_PTR ak = er->ExceptionInformation[0];
        access_kind = (ak == 0) ? "read" : ((ak == 1) ? "write" : ((ak == 8) ? "dep_exec" : "other"));
    }

    uint32_t tid = (uint32_t)GetCurrentThreadId();
    const char *role = (tid == g_main_tid) ? "main" : "worker";

    jw_puts(&jw, "{\"schema_version\":2,\"captured_utc\":");
    jw_json_str(&jw, utc);
    jw_printf(&jw, ",\"pid\":%lu,\"tid\":%u,\"thread_role\":", (unsigned long)GetCurrentProcessId(), tid);
    jw_json_str(&jw, role);
    jw_printf(&jw, ",\"exception_code_hex\":\"0x%08lX\",\"exception_name\":", (unsigned long)code);
    jw_json_str(&jw, exception_code_name(code));
    jw_printf(&jw, ",\"fault_address_hex\":\"0x%016llX\",\"access_kind\":", (unsigned long long)fault_addr);
    jw_json_str(&jw, access_kind);
    jw_puts(&jw, ",\"rip_region_kind\":");
    jw_json_str(&jw, rip_region);

    // RIP code bytes hex
    jw_puts(&jw, ",\"rip_code_hex\":\"");
    for (size_t i = 0; i < rip_bytes_len; ++i) {
        jw_printf(&jw, "%02X", (unsigned)rip_bytes[i]);
    }
    jw_printf(&jw, "\",\"rip_code_offset\":%d", rip_code_off);

    // Registers
    jw_printf(&jw,
        ",\"registers\":{\"rax\":\"0x%016llX\",\"rbx\":\"0x%016llX\",\"rcx\":\"0x%016llX\",\"rdx\":\"0x%016llX\","
        "\"rsi\":\"0x%016llX\",\"rdi\":\"0x%016llX\",\"rbp\":\"0x%016llX\",\"rsp\":\"0x%016llX\","
        "\"r8\":\"0x%016llX\",\"r9\":\"0x%016llX\",\"r10\":\"0x%016llX\",\"r11\":\"0x%016llX\","
        "\"r12\":\"0x%016llX\",\"r13\":\"0x%016llX\",\"r14\":\"0x%016llX\",\"r15\":\"0x%016llX\","
        "\"rip\":\"0x%016llX\",\"eflags\":\"0x%08lX\"}",
        (unsigned long long)ctx->Rax, (unsigned long long)ctx->Rbx, (unsigned long long)ctx->Rcx, (unsigned long long)ctx->Rdx,
        (unsigned long long)ctx->Rsi, (unsigned long long)ctx->Rdi, (unsigned long long)ctx->Rbp, (unsigned long long)ctx->Rsp,
        (unsigned long long)ctx->R8,  (unsigned long long)ctx->R9,  (unsigned long long)ctx->R10, (unsigned long long)ctx->R11,
        (unsigned long long)ctx->R12, (unsigned long long)ctx->R13, (unsigned long long)ctx->R14, (unsigned long long)ctx->R15,
        (unsigned long long)ctx->Rip, (unsigned long)ctx->EFlags);

    // BlackBox metadata
    jw_puts(&jw, ",\"phase\":");
    jw_json_str(&jw, g_bb_view ? g_bb_view->phase : "unknown");
    jw_puts(&jw, ",\"active_plugin\":");
    jw_json_str(&jw, g_bb_view ? g_bb_view->active_plugin : "");
    jw_puts(&jw, ",\"wine_proton\":");
    jw_json_str(&jw, g_wine_info);

    // Stack frames
    jw_puts(&jw, ",\"stack\":[");
    for (uint8_t f = 0; f < g_crash_unwound.depth && f < MAX_STACK_DEPTH; ++f) {
        if (f > 0u) jw_puts(&jw, ",");
        uint64_t ip = g_crash_unwound.ips[f];
        const char *mname = NULL;
        uint64_t mrva = 0;
        int has_mod = find_crash_mod_lockless(ip, &mname, &mrva);
        uint8_t is_jit = (uint8_t)((g_crash_unwound.jit_mask >> f) & 1u);
        jw_printf(&jw, "{\"index\":%u,\"ip_hex\":\"0x%016llX\",\"module\":", (unsigned)f, (unsigned long long)ip);
        jw_json_str(&jw, has_mod ? mname : "");
        jw_printf(&jw, ",\"rva_hex\":\"0x%llX\",\"is_jit_or_cave\":%s}",
            (unsigned long long)(has_mod ? mrva : 0ULL),
            (!has_mod || is_jit) ? "true" : "false");
    }
    jw_puts(&jw, "]");

    // Top 32 raw stack QWORDs (256 bytes)
    jw_puts(&jw, ",\"raw_stack_qwords\":[");
    size_t nq = stack_len / 8u;
    if (nq > 32u) nq = 32u;
    for (size_t i = 0; i < nq; ++i) {
        uint64_t qv = 0;
        memcpy(&qv, g_crash_stack_buf + i * 8u, 8u);
        if (i > 0u) jw_puts(&jw, ",");
        jw_printf(&jw, "\"0x%016llX\"", (unsigned long long)qv);
    }
    jw_puts(&jw, "]");

    // Cached PE modules + RSDS PDB GUIDs (capped cleanly)
    jw_puts(&jw, ",\"modules\":[");
    LONG mcnt = InterlockedCompareExchange(&g_crash_mod_count, 0, 0);
    if (mcnt > (LONG)ODT_CRASH_MOD_CAP) mcnt = (LONG)ODT_CRASH_MOD_CAP;
    for (LONG i = 0; i < mcnt; ++i) {
        const CrashModEntry *m = &g_crash_mods[i];
        if (i > 0) jw_puts(&jw, ",");
        jw_puts(&jw, "{\"name\":");
        jw_json_str(&jw, m->name);
        jw_printf(&jw, ",\"base_hex\":\"0x%016llX\",\"image_size\":%u,\"timestamp\":%u,\"pdb_guid\":\"",
            (unsigned long long)m->base, m->image_size, m->timestamp);
        if (m->has_pdb) {
            uint32_t d1 = 0; uint16_t d2 = 0, d3 = 0;
            memcpy(&d1, m->pdb_guid, 4u);
            memcpy(&d2, m->pdb_guid + 4, 2u);
            memcpy(&d3, m->pdb_guid + 6, 2u);
            jw_printf(&jw, "%08X%04X%04X%02X%02X%02X%02X%02X%02X%02X%02X",
                d1, (unsigned)d2, (unsigned)d3,
                (unsigned)m->pdb_guid[8], (unsigned)m->pdb_guid[9],
                (unsigned)m->pdb_guid[10], (unsigned)m->pdb_guid[11],
                (unsigned)m->pdb_guid[12], (unsigned)m->pdb_guid[13],
                (unsigned)m->pdb_guid[14], (unsigned)m->pdb_guid[15]);
        }
        jw_printf(&jw, "\",\"pdb_age\":%u}", m->pdb_age);
    }
    jw_puts(&jw, "]");

    // BlackBox last breadcrumbs (chronological)
    jw_puts(&jw, ",\"black_box_breadcrumbs\":[");
    if (g_bb_view) {
        LONG seq = InterlockedCompareExchange(&g_bb_view->log_seq, 0, 0);
        LONG total = (seq > (LONG)ODT_BB_LOG_SLOTS) ? (LONG)ODT_BB_LOG_SLOTS : seq;
        LONG start = (seq > (LONG)ODT_BB_LOG_SLOTS) ? (seq - (LONG)ODT_BB_LOG_SLOTS) : 0;
        for (LONG k = 0; k < total; ++k) {
            if (k > 0) jw_puts(&jw, ",");
            uint32_t idx = (uint32_t)((start + k) % (LONG)ODT_BB_LOG_SLOTS);
            jw_json_str(&jw, g_bb_view->logs[idx]);
        }
    }
    jw_puts(&jw, "]}\n");
    fw_flush(&jw);
    FlushFileBuffers(hf);
    CloseHandle(hf);
}

static void handle_fatal_exception_once(EXCEPTION_POINTERS *ep) {
    if (InterlockedCompareExchange(&g_crash_disabled, 0, 0) != 0) return;
    if (!ep || !ep->ExceptionRecord) return;
    DWORD code = ep->ExceptionRecord->ExceptionCode;
    // Never capture benign breakpoints or MS VC thread-naming exceptions
    if (code == EXCEPTION_BREAKPOINT || code == EXCEPTION_SINGLE_STEP || code == 0x406D1388u)
        return;
    if (InterlockedCompareExchange(&g_crash_in_progress, 1, 0) != 0) return;

    if (g_bb_view) FlushViewOfFile(g_bb_view, sizeof(OdtBlackBox));

    if (g_crash_cap_dir[0] != L'\0') {
        SYSTEMTIME st;
        GetLocalTime(&st);
        WCHAR dir_buf[DUMP_PATH_LEN];
        WCHAR file_buf[DUMP_PATH_LEN];
        _snwprintf(dir_buf, DUMP_PATH_LEN, L"%ls\\crash_%04u%02u%02u-%02u%02u%02u_pid%lu",
            g_crash_cap_dir,
            (unsigned)st.wYear, (unsigned)st.wMonth, (unsigned)st.wDay,
            (unsigned)st.wHour, (unsigned)st.wMinute, (unsigned)st.wSecond,
            (unsigned long)GetCurrentProcessId());
        dir_buf[DUMP_PATH_LEN - 1u] = L'\0';
        CreateDirectoryW(g_crash_cap_dir, NULL);
        CreateDirectoryW(dir_buf, NULL);
        _snwprintf(file_buf, DUMP_PATH_LEN, L"%ls\\crash_raw.json", dir_buf);
        file_buf[DUMP_PATH_LEN - 1u] = L'\0';
        write_crash_raw_json_to_file(ep, file_buf);
    }
}

static LONG WINAPI odt_unhandled_exception_filter(EXCEPTION_POINTERS *ep) {
    handle_fatal_exception_once(ep);
    if (g_prev_uef) return g_prev_uef(ep);
    return EXCEPTION_CONTINUE_SEARCH;
}

ODT_EXPORT int32_t OdtCrash_Init(const wchar_t *captures_dir, const wchar_t *blackbox_path, uint32_t flags) {
    (void)flags;
    char kill_env[8];
    if (GetEnvironmentVariableA("ODT_NO_CRASHWATCH", kill_env, (DWORD)sizeof(kill_env)) > 0u && kill_env[0] == '1') {
        InterlockedExchange(&g_crash_disabled, 1);
        return 1;
    }

    if (InterlockedCompareExchange(&g_crash_inited, 1, 0) != 0) {
        return 0;
    }

    if (captures_dir && captures_dir[0] != L'\0') {
        wcsncpy(g_crash_cap_dir, captures_dir, CAPTURES_DIR_LEN - 1u);
        g_crash_cap_dir[CAPTURES_DIR_LEN - 1u] = L'\0';
    }
    detect_wine_proton(g_wine_info, sizeof(g_wine_info));

    if (blackbox_path && blackbox_path[0] != L'\0') {
        wcsncpy(g_crash_bb_path, blackbox_path, DUMP_PATH_LEN - 1u);
        g_crash_bb_path[DUMP_PATH_LEN - 1u] = L'\0';

        // Preserve any previous dirty blackbox.bin -> blackbox.prev.bin for next-launch crash bundling
        HANDLE hPrev = CreateFileW(g_crash_bb_path, GENERIC_READ, FILE_SHARE_READ | FILE_SHARE_WRITE, NULL, OPEN_EXISTING, FILE_ATTRIBUTE_NORMAL, NULL);
        if (hPrev != INVALID_HANDLE_VALUE) {
            OdtBlackBox hdr;
            DWORD nr = 0;
            if (ReadFile(hPrev, &hdr, (DWORD)sizeof(hdr), &nr, NULL) && nr >= 32u &&
                hdr.magic == ODT_BB_MAGIC && hdr.clean_exit == 0) {
                CloseHandle(hPrev);
                WCHAR prev_path[DUMP_PATH_LEN];
                _snwprintf(prev_path, DUMP_PATH_LEN, L"%ls.prev", g_crash_bb_path);
                prev_path[DUMP_PATH_LEN - 1u] = L'\0';
                CopyFileW(g_crash_bb_path, prev_path, FALSE);
            } else {
                CloseHandle(hPrev);
            }
        }

        g_bb_file = CreateFileW(
            g_crash_bb_path,
            GENERIC_READ | GENERIC_WRITE,
            FILE_SHARE_READ | FILE_SHARE_WRITE,
            NULL,
            CREATE_ALWAYS,
            FILE_ATTRIBUTE_NORMAL,
            NULL);
        if (g_bb_file != INVALID_HANDLE_VALUE) {
            DWORD sz = (DWORD)sizeof(OdtBlackBox);
            if (sz < 65536u) sz = 65536u;
            g_bb_mapping = CreateFileMappingW(g_bb_file, NULL, PAGE_READWRITE, 0, sz, NULL);
            if (g_bb_mapping) {
                g_bb_view = (OdtBlackBox *)MapViewOfFile(g_bb_mapping, FILE_MAP_ALL_ACCESS, 0, 0, sz);
                if (g_bb_view) {
                    memset(g_bb_view, 0, sizeof(OdtBlackBox));
                    g_bb_view->magic = ODT_BB_MAGIC;
                    g_bb_view->version = ODT_BB_VERSION;
                    g_bb_view->pid = (uint32_t)GetCurrentProcessId();
                    g_bb_view->clean_exit = 0;
                    format_utc_now(g_bb_view->start_utc, sizeof(g_bb_view->start_utc));
                    copy_cstr(g_bb_view->wine_proton, sizeof(g_bb_view->wine_proton), g_wine_info);
                    copy_cstr(g_bb_view->phase, sizeof(g_bb_view->phase), "preloader");
                    FlushViewOfFile(g_bb_view, sizeof(OdtBlackBox));
                }
            }
        }
    }

    OdtCrash_RefreshModules();
    // Use ONLY chained SetUnhandledExceptionFilter (re-chained after Unity/Mono init via OdtCrash_RechainHandlers).
    // NEVER install VEH or VCH: Mono's VEH catches managed NullReferenceException signals
    // and returns EXCEPTION_CONTINUE_EXECUTION, which triggers VCH on every normal handled NRE.
    g_prev_uef = SetUnhandledExceptionFilter(odt_unhandled_exception_filter);
    return 0;
}

ODT_EXPORT void OdtCrash_RechainHandlers(void) {
    if (InterlockedCompareExchange(&g_crash_disabled, 0, 0) != 0) return;
    LPTOP_LEVEL_EXCEPTION_FILTER cur = SetUnhandledExceptionFilter(odt_unhandled_exception_filter);
    if (cur && cur != odt_unhandled_exception_filter) {
        g_prev_uef = cur;
    }
    OdtCrash_RefreshModules();
}

ODT_EXPORT void OdtCrash_SetBreadcrumb(const char *phase_utf8, const char *detail_utf8) {
    if (!g_bb_view) return;
    if (phase_utf8 && phase_utf8[0] != '\0')
        copy_cstr(g_bb_view->phase, sizeof(g_bb_view->phase), phase_utf8);
    if (detail_utf8)
        copy_cstr(g_bb_view->active_plugin, sizeof(g_bb_view->active_plugin), detail_utf8);
    LONG seq = InterlockedIncrement(&g_bb_view->log_seq) - 1;
    uint32_t slot = (uint32_t)(seq % (LONG)ODT_BB_LOG_SLOTS);
    snprintf(g_bb_view->logs[slot], ODT_BB_LOG_LEN, "[%s] %s",
        phase_utf8 ? phase_utf8 : "phase",
        detail_utf8 ? detail_utf8 : "");
    g_bb_view->logs[slot][ODT_BB_LOG_LEN - 1u] = '\0';
}

ODT_EXPORT void OdtCrash_AppendLog(uint64_t qpc_ticks, int32_t frame, const char *line_utf8) {
    if (!g_bb_view || !line_utf8) return;
    LONG seq = InterlockedIncrement(&g_bb_view->log_seq) - 1;
    uint32_t slot = (uint32_t)(seq % (LONG)ODT_BB_LOG_SLOTS);
    snprintf(g_bb_view->logs[slot], ODT_BB_LOG_LEN, "F%d@%llu %s",
        frame, (unsigned long long)qpc_ticks, line_utf8);
    g_bb_view->logs[slot][ODT_BB_LOG_LEN - 1u] = '\0';
}

ODT_EXPORT void OdtCrash_UpdateVitals(
    int32_t frame, uint64_t qpc_ticks,
    float ram_mb, float mono_mb, float vram_local_mb, float vram_nonlocal_mb)
{
    if (!g_bb_view) return;
    InterlockedExchange(&g_bb_view->last_frame, frame);
    InterlockedExchange64(&g_bb_view->last_qpc, (LONGLONG)qpc_ticks);
    g_bb_view->ram_mb = ram_mb;
    g_bb_view->mono_mb = mono_mb;
    g_bb_view->vram_local_mb = vram_local_mb;
    g_bb_view->vram_nonlocal_mb = vram_nonlocal_mb;
}

ODT_EXPORT void OdtCrash_MarkCleanExit(void) {
    if (g_bb_view) {
        InterlockedExchange(&g_bb_view->clean_exit, 1);
        FlushViewOfFile(g_bb_view, sizeof(OdtBlackBox));
    }
}

ODT_EXPORT int32_t OdtCrash_GetWineProton(char *out_buf, int32_t out_cap) {
    if (!out_buf || out_cap <= 0) return -1;
    if (g_wine_info[0] == '\0') detect_wine_proton(g_wine_info, sizeof(g_wine_info));
    copy_cstr(out_buf, (size_t)out_cap, g_wine_info);
    return (g_wine_info[0] != '\0') ? 1 : 0;
}

ODT_EXPORT void OdtHang_SetGameplayContext(int32_t in_raid, int32_t is_loading, const char *screen_utf8) {
    InterlockedExchange(&g_ctx_in_raid, in_raid ? 1 : 0);
    InterlockedExchange(&g_ctx_is_loading, is_loading ? 1 : 0);
    copy_cstr(g_ctx_screen, sizeof(g_ctx_screen), screen_utf8 ? screen_utf8 : "");
    if (g_bb_view) {
        InterlockedExchange(&g_bb_view->in_raid, in_raid ? 1 : 0);
        InterlockedExchange(&g_bb_view->is_loading, is_loading ? 1 : 0);
        copy_cstr(g_bb_view->screen_type, sizeof(g_bb_view->screen_type), screen_utf8 ? screen_utf8 : "");
    }
}

ODT_EXPORT int32_t OdtCrash_ReadBlackBoxJson(const wchar_t *bb_path, char **out_json) {
    if (!bb_path || !out_json) return -1;
    *out_json = NULL;
    HANDLE hf = CreateFileW(bb_path, GENERIC_READ, FILE_SHARE_READ | FILE_SHARE_WRITE, NULL, OPEN_EXISTING, FILE_ATTRIBUTE_NORMAL, NULL);
    if (hf == INVALID_HANDLE_VALUE) return -2;

    OdtBlackBox *bb = (OdtBlackBox *)calloc(1u, sizeof(OdtBlackBox));
    if (!bb) { CloseHandle(hf); return -3; }
    DWORD nr = 0;
    BOOL ok = ReadFile(hf, bb, (DWORD)sizeof(OdtBlackBox), &nr, NULL);
    CloseHandle(hf);
    if (!ok || nr < 64u || bb->magic != ODT_BB_MAGIC) {
        free(bb);
        return -4;
    }

    JsonWriter jw;
    jw_init_heap(&jw, 4096u);
    jw_printf(&jw, "{\"version\":%u,\"pid\":%u,\"clean_exit\":%s,\"start_utc\":",
        bb->version, bb->pid, bb->clean_exit ? "true" : "false");
    jw_json_str(&jw, bb->start_utc);
    jw_puts(&jw, ",\"wine_proton\":"); jw_json_str(&jw, bb->wine_proton);
    jw_puts(&jw, ",\"phase\":");       jw_json_str(&jw, bb->phase);
    jw_puts(&jw, ",\"active_plugin\":"); jw_json_str(&jw, bb->active_plugin);
    jw_puts(&jw, ",\"screen_type\":"); jw_json_str(&jw, bb->screen_type);
    jw_printf(&jw, ",\"in_raid\":%s,\"is_loading\":%s,\"last_frame\":%d,\"last_qpc\":%llu,"
        "\"ram_mb\":%.1f,\"mono_mb\":%.1f,\"vram_local_mb\":%.1f,\"vram_nonlocal_mb\":%.1f,\"breadcrumbs\":[",
        bb->in_raid ? "true" : "false", bb->is_loading ? "true" : "false",
        (int)bb->last_frame, (unsigned long long)bb->last_qpc,
        (double)bb->ram_mb, (double)bb->mono_mb, (double)bb->vram_local_mb, (double)bb->vram_nonlocal_mb);

    LONG seq = bb->log_seq;
    LONG total = (seq > (LONG)ODT_BB_LOG_SLOTS) ? (LONG)ODT_BB_LOG_SLOTS : seq;
    LONG start = (seq > (LONG)ODT_BB_LOG_SLOTS) ? (seq - (LONG)ODT_BB_LOG_SLOTS) : 0;
    for (LONG k = 0; k < total; ++k) {
        if (k > 0) jw_puts(&jw, ",");
        uint32_t idx = (uint32_t)((start + k) % (LONG)ODT_BB_LOG_SLOTS);
        bb->logs[idx][ODT_BB_LOG_LEN - 1u] = '\0';
        jw_json_str(&jw, bb->logs[idx]);
    }
    jw_puts(&jw, "]}");
    free(bb);

    if (jw.err || !jw.buf) {
        free(jw.buf);
        return -5;
    }
    *out_json = jw.buf;
    return 0;
}

#ifdef ODT_HANG_TEST
ODT_EXPORT void OdtCrash_SimulateForTest(const EXCEPTION_POINTERS *ep, const wchar_t *out_path) {
    write_crash_raw_json_to_file(ep, out_path);
}
#endif

#endif // ODT_HANGWATCH_CRASH_INCLUDED
