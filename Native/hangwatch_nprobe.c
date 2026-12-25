// -----------------------------------------------------------------------------
// ODT-Telemetry v3.0: Time-Boxed Native Counter / Histogram Probe & Safe Memory Peek
// Included from OdtHangWatch.c (compiled UCRT64, zero msvcrt.dll, zero idle cost).
//
// Strictly time-boxed & developer-gated (triple-gate / telem.dev on):
// - OdtNProbe_PeekMemory(): SEH-free, crash-proof live memory read via ReadProcessMemory
//   on GetCurrentProcess() with optional pointer-chain traversal and first-instruction
//   boundary preview (so callers can verify exact live bytes before probing).
// - OdtNProbe_Start() / OdtNProbe_Stop():
//   * Attaches up to 8 concurrent read-only x86-64 telemetry trampolines to native sites
//     (UnityPlayer.dll, GameAssembly.dll, or any loaded module).
//   * Uses a built-in x86-64 instruction-length decoder with RIP-relative ModRM relocation
//     and fail-closed rejection of split instructions, CALL/RET/short-branch opcodes, or
//     expected-bytes mismatches.
//   * Patches & reverts all sites atomically in a single stop-the-world pass (NtGetNextThread
//     fixpoint + RIP-conflict retry, VirtualProtect strictly outside thread suspension).
//   * Preserves ALL 15 GPRs, RSP, RFLAGS, and XMM0..XMM5 bit-for-bit across the probe stub.
//   * Collects lock-free call counts, per-thread TID counts (via TEB gs:[0x48]), 24-bucket
//     signed/exact/log2 value histograms, min/max/sum/mean, and top-16 exact distinct values
//     for registers, [reg+off], [[reg+off1]+off2], or caller return addresses ([rsp]).
//   * Reverts original bytes, drains in_flight == 0, verifies zero thread RIPs inside caves,
//     and frees RX cave pages cleanly on stop or unload.
// -----------------------------------------------------------------------------

#define NPROBE_MAX_SITES        8u
#define NPROBE_HIST_BUCKETS     24u
#define NPROBE_TOP_SLOTS        16u
#define NPROBE_TID_SLOTS        16u
#define NPROBE_MAX_STOLEN       32u
#define NPROBE_MAX_EXPECTED     32u
#define NPROBE_CAVE_STRIDE      512u
#define NPROBE_PATCH_MAX_TRIES  32u
#define NPROBE_PATCH_FIXPOINT   8u
#define NPROBE_STACK_THREADS    256u
#define NPROBE_INIT_THREADS     2048u

#define NPROBE_SAMPLE_NONE      0u
#define NPROBE_SAMPLE_REG       1u
#define NPROBE_SAMPLE_DEREF1    2u
#define NPROBE_SAMPLE_DEREF2    3u

#define NPROBE_VAL_U64          0u
#define NPROBE_VAL_I64          1u
#define NPROBE_VAL_U32          2u
#define NPROBE_VAL_I32          3u
#define NPROBE_VAL_U16          4u
#define NPROBE_VAL_I16          5u
#define NPROBE_VAL_U8           6u
#define NPROBE_VAL_I8           7u
#define NPROBE_VAL_F32          8u

#define NPROBE_FLAG_ALLOW_JMP   0x01u
#define NPROBE_FLAG_RETADDR     0x02u

typedef struct OdtNProbeSiteConfig {
    char     label[64];
    char     module_name[96];
    uint64_t rva;
    uint32_t patch_len;
    uint32_t expected_len;
    uint8_t  expected_bytes[NPROBE_MAX_EXPECTED];
    uint8_t  sample_kind;
    uint8_t  reg_index;
    uint8_t  value_type;
    uint8_t  flags;
    int32_t  offset1;
    int32_t  offset2;
} OdtNProbeSiteConfig;

typedef struct NProbeRegFrame {
    uint64_t gpr[16]; // 0=RAX,1=RCX,2=RDX,3=RBX,4=RSP(dummy),5=RBP,6=RSI,7=RDI,8..15=R8..R15
    uint64_t rflags;
} NProbeRegFrame;

typedef struct NProbeTopSlot {
    volatile LONG state; // 0=empty, 1=claiming, 2=ready
    uint32_t _pad;
    uint64_t value;
    volatile LONG64 count;
} NProbeTopSlot;

typedef struct NProbeTidSlot {
    volatile LONG state; // 0=empty, 1=claiming, 2=ready
    uint32_t tid;
    volatile LONG64 count;
} NProbeTidSlot;

typedef struct NProbeSiteRuntime {
    OdtNProbeSiteConfig cfg;
    uint8_t *site_addr;
    uint64_t module_base;
    uint32_t stolen_len;
    uint8_t  orig_bytes[NPROBE_MAX_STOLEN];
    uint8_t  patch_bytes[NPROBE_MAX_STOLEN];
    uint8_t *cave_base;
    uint8_t *cave_entry;
    size_t   cave_size;
    uint8_t  is_far_cave;
    uint8_t  reverted;

    volatile LONG64 in_flight;
    volatile LONG64 total_calls;
    volatile LONG64 sampled_count;
    volatile LONG64 bad_ptr_count;
    volatile LONG64 sum_signed;
    volatile LONG64 min_signed;
    volatile LONG64 max_signed;
    volatile LONG   has_minmax;
    volatile LONG64 hist[NPROBE_HIST_BUCKETS];
    volatile LONG64 top_overflow;
    NProbeTopSlot   top[NPROBE_TOP_SLOTS];
    NProbeTidSlot   tids[NPROBE_TID_SLOTS];
} NProbeSiteRuntime;

typedef struct NProbeState {
    SRWLOCK           lock;
    volatile LONG     active;
    uint32_t          site_count;
    int64_t           start_qpc;
    int64_t           stop_qpc;
    NProbeSiteRuntime sites[NPROBE_MAX_SITES];
    uint8_t          *cave_allocs[NPROBE_MAX_SITES];
    size_t            cave_alloc_sizes[NPROBE_MAX_SITES];
    uint32_t          cave_alloc_count;
} NProbeState;

static NProbeState g_nprobe = { .lock = SRWLOCK_INIT };
#ifdef ODT_HANG_TEST
static int g_nprobe_force_far_cave = 0;
#endif

// -----------------------------------------------------------------------------
// Compact x86-64 instruction-length & relocation decoder
// -----------------------------------------------------------------------------

typedef struct NProbeInsnInfo {
    uint8_t len;
    uint8_t valid;
    uint8_t has_rip_rel;
    uint8_t rip_disp_off;
    uint8_t is_jmp_rel32;
    uint8_t is_unsafe_ctrl; // CALL, RET, short branch, Jcc, indirect jmp/call, INT3
} NProbeInsnInfo;

static int nprobe_parse_modrm(
    const uint8_t *code, size_t max_len, size_t pos,
    size_t *out_next, uint8_t *out_modrm,
    uint8_t *out_has_rip, uint8_t *out_rip_off)
{
    if (pos >= max_len) return 0;
    uint8_t modrm = code[pos++];
    uint8_t mod = (modrm >> 6) & 3u;
    uint8_t rm  = modrm & 7u;
    if (out_modrm) *out_modrm = modrm;

    if (mod != 3u && rm == 4u) {
        if (pos >= max_len) return 0;
        uint8_t sib = code[pos++];
        uint8_t base = sib & 7u;
        if (mod == 0u && base == 5u) pos += 4u;
        else if (mod == 1u) pos += 1u;
        else if (mod == 2u) pos += 4u;
    } else if (mod == 0u && rm == 5u) {
        if (out_has_rip) *out_has_rip = 1u;
        if (out_rip_off) *out_rip_off = (uint8_t)pos;
        pos += 4u;
    } else if (mod == 1u) {
        pos += 1u;
    } else if (mod == 2u) {
        pos += 4u;
    }

    if (pos > max_len) return 0;
    *out_next = pos;
    return 1;
}

static NProbeInsnInfo nprobe_decode_insn(const uint8_t *code, size_t max_len) {
    NProbeInsnInfo info;
    memset(&info, 0, sizeof(info));
    if (!code || max_len == 0u) return info;

    size_t pos = 0u;
    int op66 = 0;
    uint8_t rex = 0u;

    // Legacy prefixes
    while (pos < max_len && pos < 8u) {
        uint8_t b = code[pos];
        if (b == 0xF0u || b == 0xF2u || b == 0xF3u ||
            b == 0x2Eu || b == 0x36u || b == 0x3Eu ||
            b == 0x26u || b == 0x64u || b == 0x65u) {
            pos++;
        } else if (b == 0x66u) {
            op66 = 1;
            pos++;
        } else if (b == 0x67u) {
            // 0x67 address-size override in 64-bit mode switches to 32-bit addressing; fail closed.
            return info;
        } else {
            break;
        }
    }
    if (pos >= max_len) return info;

    // VEX 2-byte / 3-byte (common in AVX2 prologues / leaf functions)
    if (code[pos] == 0xC5u || code[pos] == 0xC4u) {
        int is3 = (code[pos] == 0xC4u);
        size_t hdr = is3 ? 3u : 2u;
        if (pos + hdr + 1u >= max_len) return info;
        uint8_t map = is3 ? (code[pos + 1u] & 0x1Fu) : 1u;
        uint8_t op  = code[pos + hdr];
        pos += hdr + 1u;
        if (op == 0x77u && map == 1u) { // vzeroupper / vzeroall
            info.len = (uint8_t)pos;
            info.valid = 1u;
            return info;
        }
        uint8_t modrm = 0u;
        if (!nprobe_parse_modrm(code, max_len, pos, &pos, &modrm, &info.has_rip_rel, &info.rip_disp_off))
            return info;
        // 0F 3A map (map==3) and select map==1 opcodes take imm8
        if (map == 3u || (map == 1u && (op == 0xC2u || op == 0xC4u || op == 0xC5u || op == 0xC6u ||
                                        op == 0x70u || op == 0x71u || op == 0x72u || op == 0x73u))) {
            pos += 1u;
        }
        if (pos > max_len || pos > 15u) return info;
        info.len = (uint8_t)pos;
        info.valid = 1u;
        return info;
    }

    // REX prefix
    if ((code[pos] & 0xF0u) == 0x40u) {
        rex = code[pos++];
        if (pos >= max_len) return info;
    }

    int rex_w = (rex & 0x08u) != 0u;
    size_t imm_oz = rex_w ? 4u : (op66 ? 2u : 4u);
    uint8_t op = code[pos++];

    if (op == 0x0Fu) {
        if (pos >= max_len) return info;
        uint8_t op2 = code[pos++];

        // 3-byte opcodes: 0F 38 xx / 0F 3A xx
        if (op2 == 0x38u || op2 == 0x3Au) {
            if (pos >= max_len) return info;
            pos++; // op3
            if (!nprobe_parse_modrm(code, max_len, pos, &pos, NULL, &info.has_rip_rel, &info.rip_disp_off))
                return info;
            if (op2 == 0x3Au) pos += 1u;
            if (pos > max_len || pos > 15u) return info;
            info.len = (uint8_t)pos;
            info.valid = 1u;
            return info;
        }

        // Jcc rel32 (0F 80..8F)
        if (op2 >= 0x80u && op2 <= 0x8Fu) {
            pos += 4u;
            if (pos > max_len || pos > 15u) return info;
            info.len = (uint8_t)pos;
            info.valid = 1u;
            info.is_unsafe_ctrl = 1u;
            return info;
        }

        // 0F 05 syscall, 0F 0B ud2, 0F 31 rdtsc, 0F 77 emms, 0F A2 cpuid, 0F C8..CF bswap
        if (op2 == 0x05u || op2 == 0x0Bu || op2 == 0x31u || op2 == 0x77u || op2 == 0xA2u ||
            (op2 >= 0xC8u && op2 <= 0xCFu)) {
            info.len = (uint8_t)pos;
            info.valid = 1u;
            if (op2 == 0x0Bu) info.is_unsafe_ctrl = 1u;
            return info;
        }

        // Standard 2-byte ModRM opcodes: SSE/AVX-legacy moves, cmov, setcc, movzx/movsx, imul, bt*, shld/shrd, nop(0F 1F), prefetch(0F 18)
        int need_imm8 = (op2 == 0x70u || op2 == 0x71u || op2 == 0x72u || op2 == 0x73u ||
                         op2 == 0xA4u || op2 == 0xACu || op2 == 0xBAu ||
                         op2 == 0xC2u || op2 == 0xC4u || op2 == 0xC5u || op2 == 0xC6u);
        if ((op2 >= 0x10u && op2 <= 0x1Fu) ||
            (op2 >= 0x28u && op2 <= 0x2Fu) ||
            (op2 >= 0x40u && op2 <= 0x7Fu && op2 != 0x77u) ||
            (op2 >= 0x90u && op2 <= 0x9Fu) ||
            op2 == 0xA3u || op2 == 0xA4u || op2 == 0xA5u || op2 == 0xABu || op2 == 0xACu ||
            op2 == 0xADu || op2 == 0xAEu || op2 == 0xAFu ||
            (op2 >= 0xB0u && op2 <= 0xC7u) ||
            (op2 >= 0xD0u)) {
            if (!nprobe_parse_modrm(code, max_len, pos, &pos, NULL, &info.has_rip_rel, &info.rip_disp_off))
                return info;
            if (need_imm8) pos += 1u;
            if (pos > max_len || pos > 15u) return info;
            info.len = (uint8_t)pos;
            info.valid = 1u;
            return info;
        }
        return info;
    }

    // 1-byte opcodes
    if ((op >= 0x50u && op <= 0x5Fu) || op == 0x90u || op == 0x98u || op == 0x99u ||
        op == 0x9Cu || op == 0x9Du || op == 0xC9u || op == 0xF8u || op == 0xF9u ||
        op == 0xFCu || op == 0xFDu) {
        info.len = (uint8_t)pos;
        info.valid = 1u;
        return info;
    }

    if (op == 0xCCu || op == 0xC3u || op == 0xCBu || op == 0xF4u) {
        info.len = (uint8_t)pos;
        info.valid = 1u;
        info.is_unsafe_ctrl = 1u;
        return info;
    }
    if (op == 0xC2u || op == 0xCAu) {
        pos += 2u;
        if (pos > max_len) return info;
        info.len = (uint8_t)pos;
        info.valid = 1u;
        info.is_unsafe_ctrl = 1u;
        return info;
    }
    if (op == 0xC8u) { // enter imm16, imm8
        pos += 3u;
        if (pos > max_len) return info;
        info.len = (uint8_t)pos;
        info.valid = 1u;
        return info;
    }

    // Short branches / loops
    if ((op >= 0x70u && op <= 0x7Fu) || (op >= 0xE0u && op <= 0xE3u) || op == 0xEBu) {
        pos += 1u;
        if (pos > max_len) return info;
        info.len = (uint8_t)pos;
        info.valid = 1u;
        info.is_unsafe_ctrl = 1u;
        return info;
    }
    if (op == 0xE8u || op == 0xE9u) {
        pos += 4u;
        if (pos > max_len) return info;
        info.len = (uint8_t)pos;
        info.valid = 1u;
        if (op == 0xE9u) info.is_jmp_rel32 = 1u;
        else info.is_unsafe_ctrl = 1u;
        return info;
    }

    // PUSH imm8 / imm32
    if (op == 0x6Au) { pos += 1u; }
    else if (op == 0x68u) { pos += imm_oz; }
    // ALU r/m, reg or reg, r/m (00..3F except 04/05/0C/0D/.../3C/3D)
    else if (op < 0x40u) {
        uint8_t low = op & 7u;
        if (low <= 3u) {
            if (!nprobe_parse_modrm(code, max_len, pos, &pos, NULL, &info.has_rip_rel, &info.rip_disp_off))
                return info;
        } else if (low == 4u) {
            pos += 1u;
        } else if (low == 5u) {
            pos += imm_oz;
        } else {
            return info;
        }
    }
    // MOVSXD (63), IMUL (69, 6B)
    else if (op == 0x63u || op == 0x69u || op == 0x6Bu) {
        if (!nprobe_parse_modrm(code, max_len, pos, &pos, NULL, &info.has_rip_rel, &info.rip_disp_off))
            return info;
        if (op == 0x69u) pos += imm_oz;
        else if (op == 0x6Bu) pos += 1u;
    }
    // 80..8F (ALU imm, TEST, XCHG, MOV, LEA, POP r/m)
    else if (op >= 0x80u && op <= 0x8Fu) {
        if (op == 0x82u) return info;
        if (!nprobe_parse_modrm(code, max_len, pos, &pos, NULL, &info.has_rip_rel, &info.rip_disp_off))
            return info;
        if (op == 0x80u || op == 0x83u) pos += 1u;
        else if (op == 0x81u) pos += imm_oz;
    }
    // XCHG rAX, reg (91..97)
    else if (op >= 0x91u && op <= 0x97u) {
        // no operands
    }
    // TEST AL/rAX, imm (A8/A9), string ops (A4..A7, AA..AF)
    else if (op == 0xA8u) { pos += 1u; }
    else if (op == 0xA9u) { pos += imm_oz; }
    else if ((op >= 0xA4u && op <= 0xA7u) || (op >= 0xAAu && op <= 0xAFu)) {
        // no extra bytes
    }
    // MOV r8, imm8 (B0..B7)
    else if (op >= 0xB0u && op <= 0xB7u) {
        pos += 1u;
    }
    // MOV r64/32/16, imm (B8..BF)
    else if (op >= 0xB8u && op <= 0xBFu) {
        pos += rex_w ? 8u : (op66 ? 2u : 4u);
    }
    // Shifts (C0/C1/D0..D3), MOV r/m, imm (C6/C7)
    else if (op == 0xC0u || op == 0xC1u || op == 0xC6u || op == 0xC7u ||
             (op >= 0xD0u && op <= 0xD3u)) {
        if (!nprobe_parse_modrm(code, max_len, pos, &pos, NULL, &info.has_rip_rel, &info.rip_disp_off))
            return info;
        if (op == 0xC0u || op == 0xC1u || op == 0xC6u) pos += 1u;
        else if (op == 0xC7u) pos += imm_oz;
    }
    // Unary Grp3 (F6/F7) and Inc/Dec/Call/Jmp/Push Grp4/5 (FE/FF)
    else if (op == 0xF6u || op == 0xF7u || op == 0xFEu || op == 0xFFu) {
        uint8_t modrm = 0u;
        if (!nprobe_parse_modrm(code, max_len, pos, &pos, &modrm, &info.has_rip_rel, &info.rip_disp_off))
            return info;
        uint8_t reg_op = (modrm >> 3) & 7u;
        if (op == 0xF6u && (reg_op == 0u || reg_op == 1u)) pos += 1u;
        else if (op == 0xF7u && (reg_op == 0u || reg_op == 1u)) pos += imm_oz;
        else if (op == 0xFFu && (reg_op == 2u || reg_op == 3u || reg_op == 4u || reg_op == 5u)) {
            info.is_unsafe_ctrl = 1u;
        }
    }
    else {
        return info;
    }

    if (pos > max_len || pos > 15u) return info;
    info.len = (uint8_t)pos;
    info.valid = 1u;
    return info;
}

// -----------------------------------------------------------------------------
// Stop-the-world code patcher (Wine/Proton hardened: VirtualProtect outside suspend)
// -----------------------------------------------------------------------------

typedef LONG NPROBE_NTSTATUS;
typedef NPROBE_NTSTATUS (NTAPI *fn_NProbeNtGetNextThread_t)(
    HANDLE ProcessHandle, HANDLE ThreadHandle, ACCESS_MASK DesiredAccess,
    ULONG HandleAttributes, ULONG Flags, PHANDLE NewThreadHandle);

static fn_NProbeNtGetNextThread_t nprobe_get_nt_next_thread(void) {
    static volatile LONG s_init = 0;
    static fn_NProbeNtGetNextThread_t s_fn = NULL;
    if (InterlockedCompareExchange(&s_init, 0, 0) == 0) {
        HMODULE ntdll = GetModuleHandleW(L"ntdll.dll");
        if (ntdll) {
            s_fn = (fn_NProbeNtGetNextThread_t)(void *)GetProcAddress(ntdll, "NtGetNextThread");
        }
        InterlockedExchange(&s_init, 1);
    }
    return s_fn;
}

typedef struct NProbePatchOp {
    uint8_t       *target;
    const uint8_t *bytes;
    uint32_t       len;
} NProbePatchOp;

typedef struct NProbeAddrRange {
    uintptr_t start;
    uintptr_t end;
} NProbeAddrRange;

static int nprobe_collect_threads_nt(
    fn_NProbeNtGetNextThread_t fn_next, DWORD self_tid,
    HANDLE *handles, DWORD *tids, size_t *count, size_t cap,
    HANDLE *deferred_close, size_t *deferred_count, size_t deferred_cap,
    int *added_new)
{
    HANDLE cur = NULL;
    HANDLE self_proc = GetCurrentProcess();
    const ACCESS_MASK access = THREAD_SUSPEND_RESUME | THREAD_GET_CONTEXT | THREAD_QUERY_LIMITED_INFORMATION;
    for (;;) {
        HANDLE next = NULL;
        NPROBE_NTSTATUS st = fn_next(self_proc, cur, access, 0, 0, &next);
        if (cur) {
            if (*deferred_count < deferred_cap) deferred_close[(*deferred_count)++] = cur;
            else CloseHandle(cur);
            cur = NULL;
        }
        if (st == (NPROBE_NTSTATUS)0x8000001AL) return 1; // STATUS_NO_MORE_ENTRIES
        if (st < 0 || !next) return 0;

        DWORD tid = GetThreadId(next);
        if (tid == 0u || tid == self_tid) {
            cur = next;
            continue;
        }
        int seen = 0;
        for (size_t i = 0; i < *count; ++i) {
            if (tids[i] == tid) { seen = 1; break; }
        }
        if (!seen) {
            if (*count >= cap) {
                cur = next;
                if (*deferred_count < deferred_cap) deferred_close[(*deferred_count)++] = cur;
                else CloseHandle(cur);
                return 0; // Thread capacity exceeded; fail closed instead of leaving threads unsuspended
            }
            HANDLE dup = NULL;
            if (!DuplicateHandle(self_proc, next, self_proc, &dup, access, FALSE, 0) || !dup) {
                cur = next;
                if (*deferred_count < deferred_cap) deferred_close[(*deferred_count)++] = cur;
                else CloseHandle(cur);
                return 0;
            }
            handles[*count] = dup;
            tids[*count] = tid;
            (*count)++;
            if (added_new) *added_new = 1;
        }
        cur = next;
    }
}

static int nprobe_collect_threads_snap(DWORD self_tid, HANDLE *handles, DWORD *tids, size_t *count, size_t cap) {
    HANDLE snap = CreateToolhelp32Snapshot(TH32CS_SNAPTHREAD, 0);
    if (snap == INVALID_HANDLE_VALUE) return 0;
    DWORD self_pid = GetCurrentProcessId();
    THREADENTRY32 te;
    te.dwSize = sizeof(te);
    int ok = 1;
    if (Thread32First(snap, &te)) {
        do {
            if (te.th32OwnerProcessID != self_pid || te.th32ThreadID == self_tid) continue;
            if (*count >= cap) { ok = 0; break; }
            HANDLE h = OpenThread(THREAD_SUSPEND_RESUME | THREAD_GET_CONTEXT | THREAD_QUERY_LIMITED_INFORMATION, FALSE, te.th32ThreadID);
            if (h) {
                handles[*count] = h;
                tids[*count] = te.th32ThreadID;
                (*count)++;
            }
        } while (Thread32Next(snap, &te));
    }
    CloseHandle(snap);
    return ok;
}

// Suspends all sibling threads, verifies no thread RIP lies in [watch_ranges], and
// optionally applies patch_ops (if patch_count > 0) before resuming every thread.
static int nprobe_stw_execute(
    const NProbePatchOp *ops, size_t op_count,
    const NProbeAddrRange *watch_ranges, size_t watch_count)
{
    uintptr_t page_addrs[NPROBE_MAX_SITES * 2u];
    DWORD     page_old_prot[NPROBE_MAX_SITES * 2u];
    size_t    page_count = 0u;

    // 1. Switch target pages to PAGE_EXECUTE_READWRITE *before* suspending threads.
    for (size_t i = 0; i < op_count; ++i) {
        uintptr_t p0 = (uintptr_t)ops[i].target & ~(uintptr_t)0xFFFull;
        uintptr_t p1 = ((uintptr_t)ops[i].target + ops[i].len - 1u) & ~(uintptr_t)0xFFFull;
        for (uintptr_t pg = p0; pg <= p1; pg += 0x1000u) {
            int dup = 0;
            for (size_t k = 0; k < page_count; ++k) {
                if (page_addrs[k] == pg) { dup = 1; break; }
            }
            if (!dup && page_count < NPROBE_MAX_SITES * 2u) {
                DWORD oldp = 0;
                if (!VirtualProtect((void *)pg, 0x1000u, PAGE_EXECUTE_READWRITE, &oldp)) {
                    for (size_t k = 0; k < page_count; ++k) {
                        DWORD tmp = 0;
                        VirtualProtect((void *)page_addrs[k], 0x1000u, page_old_prot[k], &tmp);
                    }
                    return 0;
                }
                page_addrs[page_count] = pg;
                page_old_prot[page_count] = oldp;
                page_count++;
            }
        }
    }

    DWORD self_tid = GetCurrentThreadId();
    fn_NProbeNtGetNextThread_t fn_next = nprobe_get_nt_next_thread();
    int success = 0;

    HANDLE *handles = (HANDLE *)HeapAlloc(GetProcessHeap(), 0, NPROBE_INIT_THREADS * sizeof(HANDLE));
    DWORD  *tids    = (DWORD *)HeapAlloc(GetProcessHeap(), 0, NPROBE_INIT_THREADS * sizeof(DWORD));
    HANDLE *defer   = (HANDLE *)HeapAlloc(GetProcessHeap(), 0, NPROBE_INIT_THREADS * sizeof(HANDLE));
    if (!handles || !tids || !defer) {
        if (handles) HeapFree(GetProcessHeap(), 0, handles);
        if (tids)    HeapFree(GetProcessHeap(), 0, tids);
        if (defer)   HeapFree(GetProcessHeap(), 0, defer);
        for (size_t k = 0; k < page_count; ++k) {
            DWORD tmp = 0;
            VirtualProtect((void *)page_addrs[k], 0x1000u, page_old_prot[k], &tmp);
        }
        return 0;
    }

    for (uint32_t attempt = 0; attempt < NPROBE_PATCH_MAX_TRIES; ++attempt) {
        size_t count = 0u;
        size_t defer_cnt = 0u;
        size_t suspended = 0u;
        int nt_ok = 0;
        int snap_ok = 0;

        if (fn_next) {
            int added = 0;
            nt_ok = nprobe_collect_threads_nt(fn_next, self_tid, handles, tids, &count, NPROBE_INIT_THREADS, defer, &defer_cnt, NPROBE_INIT_THREADS, &added);
        }
        if (!nt_ok) {
            for (size_t i = 0; i < count; ++i) {
                if (handles[i]) { CloseHandle(handles[i]); handles[i] = NULL; }
            }
            count = 0u;
            snap_ok = nprobe_collect_threads_snap(self_tid, handles, tids, &count, NPROBE_INIT_THREADS);
        }

        // Suspend collected threads (and run fixpoint rounds if NtGetNextThread is available)
        int converged = nt_ok ? 0 : snap_ok;
        if (nt_ok || snap_ok) {
            for (uint32_t pass = 0; pass < (nt_ok ? NPROBE_PATCH_FIXPOINT : 1u); ++pass) {
                for (size_t i = suspended; i < count; ++i) {
                    if (SuspendThread(handles[i]) == (DWORD)-1) {
                        // Thread already exited; close handle and clear slot
                        CloseHandle(handles[i]);
                        handles[i] = NULL;
                    }
                }
                suspended = count;
                if (!nt_ok) break;
                int added = 0;
                if (!nprobe_collect_threads_nt(fn_next, self_tid, handles, tids, &count, NPROBE_INIT_THREADS, defer, &defer_cnt, NPROBE_INIT_THREADS, &added)) {
                    converged = 0;
                    break;
                }
                if (!added) {
                    converged = 1;
                    break;
                }
            }
        }

        // Check RIP of every suspended thread against all patch & watch ranges.
        // Fail closed if thread enumeration failed, fixpoint did not converge, or any thread remained unsuspended.
        int conflict = (!converged || suspended < count) ? 1 : 0;
        for (size_t i = 0; !conflict && i < suspended; ++i) {
            if (!handles[i]) continue;
            CONTEXT ctx;
            memset(&ctx, 0, sizeof(ctx));
            ctx.ContextFlags = CONTEXT_CONTROL;
            if (!GetThreadContext(handles[i], &ctx)) {
                DWORD exit_code = 0;
                if (GetExitCodeThread(handles[i], &exit_code) && exit_code != STILL_ACTIVE) {
                    continue; // Thread exited before context read
                }
                conflict = 1;
                break;
            }
            uintptr_t rip = (uintptr_t)ctx.Rip;
            for (size_t k = 0; k < op_count; ++k) {
                uintptr_t s = (uintptr_t)ops[k].target;
                if (rip >= s && rip < s + ops[k].len) { conflict = 1; break; }
            }
            if (!conflict) {
                for (size_t k = 0; k < watch_count; ++k) {
                    if (rip >= watch_ranges[k].start && rip < watch_ranges[k].end) {
                        conflict = 1;
                        break;
                    }
                }
            }
            if (conflict) break;
        }

        if (!conflict) {
            for (size_t k = 0; k < op_count; ++k) {
                memcpy(ops[k].target, ops[k].bytes, ops[k].len);
                FlushInstructionCache(GetCurrentProcess(), ops[k].target, ops[k].len);
            }
            success = 1;
        }

        for (size_t i = 0; i < suspended; ++i) {
            if (handles[i]) ResumeThread(handles[i]);
        }
        for (size_t i = 0; i < count; ++i) {
            if (handles[i]) CloseHandle(handles[i]);
        }
        for (size_t i = 0; i < defer_cnt; ++i) {
            if (defer[i]) CloseHandle(defer[i]);
        }

        if (success) break;
        Sleep(1);
    }

    HeapFree(GetProcessHeap(), 0, handles);
    HeapFree(GetProcessHeap(), 0, tids);
    HeapFree(GetProcessHeap(), 0, defer);

    for (size_t k = 0; k < page_count; ++k) {
        DWORD tmp = 0;
        VirtualProtect((void *)page_addrs[k], 0x1000u, page_old_prot[k], &tmp);
    }
    return success;
}

// -----------------------------------------------------------------------------
// Near-RIP RW -> RX cave allocator (within +/- 2046 MB of target site)
// -----------------------------------------------------------------------------

static uint8_t *nprobe_try_alloc_in_free_region(
    uintptr_t region_base,
    size_t region_size,
    size_t size,
    uintptr_t min_addr,
    uintptr_t max_addr,
    uintptr_t gran,
    int downward)
{
    uintptr_t region_end = (region_size <= UINTPTR_MAX - region_base)
        ? (region_base + region_size)
        : max_addr;
    uintptr_t clamped_start = (region_base < min_addr) ? min_addr : region_base;
    uintptr_t clamped_end = (region_end > max_addr) ? max_addr : region_end;
    if (clamped_start > UINTPTR_MAX - (gran - 1u)) return NULL;
    clamped_start = (clamped_start + gran - 1u) & ~(gran - 1u);

    if (clamped_end <= clamped_start || (clamped_end - clamped_start) < size)
        return NULL;

    uintptr_t max_cand = (clamped_end - size) & ~(gran - 1u);
    if (max_cand < clamped_start)
        return NULL;

    // Try up to 8 stepped 64 KB candidates within the free region in case of transient races
    for (int attempt = 0; attempt < 8; ++attempt) {
        uintptr_t step = (uintptr_t)attempt * gran;
        if (step > max_cand - clamped_start) break;
        uintptr_t cand = downward ? (max_cand - step) : (clamped_start + step);
        if (cand >= min_addr && cand <= max_addr && (max_addr - cand) >= size) {
            void *mem = VirtualAlloc((LPVOID)cand, size, MEM_RESERVE | MEM_COMMIT, PAGE_READWRITE);
            if (mem) return (uint8_t *)mem;
        }
    }
    return NULL;
}

static uint8_t *nprobe_alloc_near_rip(uintptr_t target, size_t size) {
    SYSTEM_INFO si;
    GetSystemInfo(&si);
    uintptr_t gran = (uintptr_t)si.dwAllocationGranularity;
    if (gran < 0x10000u) gran = 0x10000u;
    if (size == 0u || size > SIZE_MAX - (gran - 1u)) return NULL;
    size = (size + gran - 1u) & ~(gran - 1u);

    const uintptr_t max_dist = 0x7FE00000ULL; // 2046 MB (full +/-2 GB rel32 reach with 2 MB margin)
    uintptr_t min_addr = (target > max_dist) ? (target - max_dist) : 0x10000u;
    uintptr_t max_addr = (target <= UINTPTR_MAX - max_dist) ? (target + max_dist) : UINTPTR_MAX;
    if (min_addr < (uintptr_t)si.lpMinimumApplicationAddress)
        min_addr = (uintptr_t)si.lpMinimumApplicationAddress;
    if (max_addr > (uintptr_t)si.lpMaximumApplicationAddress)
        max_addr = (uintptr_t)si.lpMaximumApplicationAddress;
    if (max_addr <= min_addr || (max_addr - min_addr) < size)
        return NULL;

    // 1. Scan upward from target first via VirtualQuery region jumps.
    uintptr_t cur = (target <= UINTPTR_MAX - gran)
        ? ((target + gran) & ~(gran - 1u))
        : max_addr;
    while (cur < max_addr && (max_addr - cur) >= size) {
        MEMORY_BASIC_INFORMATION mbi;
        if (VirtualQuery((LPCVOID)cur, &mbi, sizeof(mbi)) == 0) break;
        if (mbi.State == MEM_FREE) {
            uint8_t *mem = nprobe_try_alloc_in_free_region(
                (uintptr_t)mbi.BaseAddress, mbi.RegionSize, size, min_addr, max_addr, gran, 0);
            if (mem) return mem;
        }
        uintptr_t base = (uintptr_t)mbi.BaseAddress;
        if (mbi.RegionSize == 0u || mbi.RegionSize > UINTPTR_MAX - base) break;
        uintptr_t next = base + mbi.RegionSize;
        if (next <= cur || next > UINTPTR_MAX - (gran - 1u)) break;
        cur = (next + gran - 1u) & ~(gran - 1u);
    }

    // 2. Scan below target via a single forward VirtualQuery pass over [min_addr, target).
    // Windows VirtualQuery always returns mbi.BaseAddress == page-aligned query address, so a
    // backward 64 KB walk wastes up to 32k syscalls and retries the top of the same free span.
    // Collect the highest 256 suitable MEM_FREE spans and try top-down (closest to target first).
    typedef struct {
        uintptr_t start;
        uintptr_t end;
    } NProbeFreeSpan;

    enum { NPROBE_FREE_SPAN_RING = 256 };
    NProbeFreeSpan spans[NPROBE_FREE_SPAN_RING];
    size_t span_total = 0u;

    cur = min_addr;
    while (cur < target) {
        MEMORY_BASIC_INFORMATION mbi;
        if (VirtualQuery((LPCVOID)cur, &mbi, sizeof(mbi)) == 0) break;
        uintptr_t base = (uintptr_t)mbi.BaseAddress;
        if (mbi.RegionSize == 0u || mbi.RegionSize > UINTPTR_MAX - base) break;
        uintptr_t next = base + mbi.RegionSize;

        if (mbi.State == MEM_FREE) {
            uintptr_t cs = (base < min_addr) ? min_addr : base;
            uintptr_t ce = (next > target) ? target : next;
            if (cs <= UINTPTR_MAX - (gran - 1u)) {
                cs = (cs + gran - 1u) & ~(gran - 1u);
                if (ce > cs && (ce - cs) >= size) {
                    spans[span_total % NPROBE_FREE_SPAN_RING].start = cs;
                    spans[span_total % NPROBE_FREE_SPAN_RING].end = ce;
                    span_total++;
                }
            }
        }
        if (next <= cur) break;
        cur = next;
    }

    size_t to_try = (span_total < (size_t)NPROBE_FREE_SPAN_RING) ? span_total : (size_t)NPROBE_FREE_SPAN_RING;
    for (size_t i = 0u; i < to_try; ++i) {
        size_t idx = (span_total - 1u - i) % (size_t)NPROBE_FREE_SPAN_RING;
        uint8_t *mem = nprobe_try_alloc_in_free_region(
            spans[idx].start,
            spans[idx].end - spans[idx].start,
            size,
            min_addr,
            max_addr,
            gran,
            1);
        if (mem) return mem;
    }

    return NULL;
}

// -----------------------------------------------------------------------------
// Hot-path sample recorder (called from RX trampoline with full reg frame)
// Pure integer math only: zero float/double instructions, zero allocations, zero syscalls.
// -----------------------------------------------------------------------------

static uint32_t nprobe_bucket_for_signed(int64_t v) {
    if (v < 0) return 0u;
    uint64_t u = (uint64_t)v;
    if (u <= 8ULL) return (uint32_t)(1u + u); // buckets 1..9 == exact 0..8
    if (u <= 15ULL) return 10u;
    if (u <= 31ULL) return 11u;
    if (u <= 63ULL) return 12u;
    if (u <= 127ULL) return 13u;
    if (u <= 255ULL) return 14u;
    if (u <= 511ULL) return 15u;
    if (u <= 1023ULL) return 16u;
    if (u <= 2047ULL) return 17u;
    if (u <= 4095ULL) return 18u;
    if (u <= 16383ULL) return 19u;
    if (u <= 65535ULL) return 20u;
    if (u <= 1048575ULL) return 21u;
    return 22u;
}

static inline int nprobe_is_plausible_user_ptr(uint64_t p) {
    return (p >= 0x10000ULL && p <= 0x00007FFFFFFEFFFFULL);
}

static inline uint32_t nprobe_fast_tid(void) {
#if defined(__x86_64__)
    uint32_t tid;
    __asm__ __volatile__("movl %%gs:0x48, %0" : "=r"(tid));
    return tid;
#else
    return (uint32_t)GetCurrentThreadId();
#endif
}

static void nprobe_record_tid(NProbeSiteRuntime *s, uint32_t tid) {
    for (uint32_t i = 0; i < NPROBE_TID_SLOTS; ++i) {
        LONG st = InterlockedCompareExchange(&s->tids[i].state, 0, 0);
        if (st == 1) {
            for (int spin = 0; spin < 1024 && st == 1; ++spin) {
                YieldProcessor();
                st = InterlockedCompareExchange(&s->tids[i].state, 0, 0);
            }
        }
        if (st == 2 && s->tids[i].tid == tid) {
            InterlockedIncrement64(&s->tids[i].count);
            return;
        }
        if (st == 0) {
            if (InterlockedCompareExchange(&s->tids[i].state, 1, 0) == 0) {
                s->tids[i].tid = tid;
                InterlockedExchange64(&s->tids[i].count, 1);
                InterlockedExchange(&s->tids[i].state, 2);
                return;
            }
            // Lost race; spin briefly until winner publishes state == 2
            st = InterlockedCompareExchange(&s->tids[i].state, 0, 0);
            for (int spin = 0; spin < 1024 && st == 1; ++spin) {
                YieldProcessor();
                st = InterlockedCompareExchange(&s->tids[i].state, 0, 0);
            }
            if (st == 2 && s->tids[i].tid == tid) {
                InterlockedIncrement64(&s->tids[i].count);
                return;
            }
        }
    }
}

static void nprobe_record_top_val(NProbeSiteRuntime *s, uint64_t val) {
    for (uint32_t i = 0; i < NPROBE_TOP_SLOTS; ++i) {
        LONG st = InterlockedCompareExchange(&s->top[i].state, 0, 0);
        if (st == 1) {
            for (int spin = 0; spin < 1024 && st == 1; ++spin) {
                YieldProcessor();
                st = InterlockedCompareExchange(&s->top[i].state, 0, 0);
            }
        }
        if (st == 2 && s->top[i].value == val) {
            InterlockedIncrement64(&s->top[i].count);
            return;
        }
        if (st == 0) {
            if (InterlockedCompareExchange(&s->top[i].state, 1, 0) == 0) {
                s->top[i].value = val;
                InterlockedExchange64(&s->top[i].count, 1);
                InterlockedExchange(&s->top[i].state, 2);
                return;
            }
            st = InterlockedCompareExchange(&s->top[i].state, 0, 0);
            for (int spin = 0; spin < 1024 && st == 1; ++spin) {
                YieldProcessor();
                st = InterlockedCompareExchange(&s->top[i].state, 0, 0);
            }
            if (st == 2 && s->top[i].value == val) {
                InterlockedIncrement64(&s->top[i].count);
                return;
            }
        }
    }
    InterlockedIncrement64(&s->top_overflow);
}

static __attribute__((noinline)) void nprobe_record_sample(const NProbeRegFrame *regs, uint32_t site_idx) {
    if (site_idx >= NPROBE_MAX_SITES) return;
    NProbeSiteRuntime *s = &g_nprobe.sites[site_idx];

    InterlockedIncrement64(&s->total_calls);
    nprobe_record_tid(s, nprobe_fast_tid());

    uint8_t kind = s->cfg.sample_kind;
    if (kind == NPROBE_SAMPLE_NONE) return;

    uint8_t ridx = s->cfg.reg_index & 15u;
    uint64_t base_val = (ridx == 4u)
        ? ((uint64_t)(uintptr_t)regs + (uint64_t)sizeof(NProbeRegFrame))
        : regs->gpr[ridx];

    uint64_t raw = 0ULL;
    if (kind == NPROBE_SAMPLE_REG) {
        raw = base_val;
    } else {
        DWORD saved_err = GetLastError();
        HANDLE self = GetCurrentProcess();
        SIZE_T got = 0;
        uint64_t addr = base_val + (uint64_t)(int64_t)s->cfg.offset1;
        if (!nprobe_is_plausible_user_ptr(addr)) {
            InterlockedIncrement64(&s->bad_ptr_count);
            InterlockedIncrement64(&s->hist[23]);
            SetLastError(saved_err);
            return;
        }
        if (kind == NPROBE_SAMPLE_DEREF2) {
            uint64_t mid = 0ULL;
            if (!ReadProcessMemory(self, (LPCVOID)(uintptr_t)addr, &mid, 8u, &got) || got != 8u) {
                InterlockedIncrement64(&s->bad_ptr_count);
                InterlockedIncrement64(&s->hist[23]);
                SetLastError(saved_err);
                return;
            }
            addr = mid + (uint64_t)(int64_t)s->cfg.offset2;
            if (!nprobe_is_plausible_user_ptr(addr)) {
                InterlockedIncrement64(&s->bad_ptr_count);
                InterlockedIncrement64(&s->hist[23]);
                SetLastError(saved_err);
                return;
            }
        }
        SIZE_T want = 8u;
        switch (s->cfg.value_type) {
            case NPROBE_VAL_U8:
            case NPROBE_VAL_I8:  want = 1u; break;
            case NPROBE_VAL_U16:
            case NPROBE_VAL_I16: want = 2u; break;
            case NPROBE_VAL_U32:
            case NPROBE_VAL_I32:
            case NPROBE_VAL_F32: want = 4u; break;
            default:             want = 8u; break;
        }
        if (!ReadProcessMemory(self, (LPCVOID)(uintptr_t)addr, &raw, want, &got) || got != want) {
            InterlockedIncrement64(&s->bad_ptr_count);
            InterlockedIncrement64(&s->hist[23]);
            SetLastError(saved_err);
            return;
        }
        SetLastError(saved_err);
    }

    int64_t sval = 0;
    uint64_t canon_raw = raw;
    switch (s->cfg.value_type) {
        case NPROBE_VAL_I8:  sval = (int64_t)(int8_t)(raw & 0xFFu);         canon_raw = (uint64_t)sval; break;
        case NPROBE_VAL_U8:  sval = (int64_t)(uint8_t)(raw & 0xFFu);        canon_raw = (uint64_t)sval; break;
        case NPROBE_VAL_I16: sval = (int64_t)(int16_t)(raw & 0xFFFFu);      canon_raw = (uint64_t)sval; break;
        case NPROBE_VAL_U16: sval = (int64_t)(uint16_t)(raw & 0xFFFFu);     canon_raw = (uint64_t)sval; break;
        case NPROBE_VAL_I32: sval = (int64_t)(int32_t)(raw & 0xFFFFFFFFu);  canon_raw = (uint64_t)sval; break;
        case NPROBE_VAL_U32: sval = (int64_t)(uint32_t)(raw & 0xFFFFFFFFu); canon_raw = (uint64_t)sval; break;
        case NPROBE_VAL_F32: {
            // Store exact IEEE-754 u32 bits in top-K; bucket by integer sign/exponent rough scale?
            // Keep integer-only path: bucket raw sign bit (<0 if negative float), track exact bit patterns in top-K.
            uint32_t bits = (uint32_t)(raw & 0xFFFFFFFFu);
            canon_raw = (uint64_t)bits;
            sval = (bits & 0x80000000u) ? -1 : (int64_t)((bits >> 23) & 0xFFu);
            break;
        }
        case NPROBE_VAL_I64: sval = (int64_t)raw; canon_raw = raw; break;
        default:             sval = (int64_t)raw; canon_raw = raw; break; // U64
    }

    InterlockedIncrement64(&s->sampled_count);
    nprobe_record_top_val(s, canon_raw);

    if ((s->cfg.flags & NPROBE_FLAG_RETADDR) != 0u) {
        // Return addresses are high 64-bit code pointers; histogramming numeric magnitude is noise.
        return;
    }

    uint32_t bkt = (s->cfg.value_type == NPROBE_VAL_U64 && raw > (uint64_t)INT64_MAX)
        ? 22u
        : nprobe_bucket_for_signed(sval);
    InterlockedIncrement64(&s->hist[bkt]);
    InterlockedExchangeAdd64(&s->sum_signed, (LONGLONG)sval);

    // min_signed and max_signed are pre-initialized to INT64_MAX / INT64_MIN in OdtNProbe_Start,
    // so concurrent first samples converge lock-freely without clobbering each other.
    for (;;) {
        LONGLONG cur = InterlockedCompareExchange64(&s->min_signed, 0, 0);
        if (sval >= (int64_t)cur) break;
        if (InterlockedCompareExchange64(&s->min_signed, (LONGLONG)sval, cur) == cur) break;
    }
    for (;;) {
        LONGLONG cur = InterlockedCompareExchange64(&s->max_signed, 0, 0);
        if (sval <= (int64_t)cur) break;
        if (InterlockedCompareExchange64(&s->max_signed, (LONGLONG)sval, cur) == cur) break;
    }
    InterlockedExchange(&s->has_minmax, 1);
}

// -----------------------------------------------------------------------------
// Trampoline emitter
// -----------------------------------------------------------------------------

static size_t nprobe_emit_trampoline(
    uint8_t *dst,
    uint32_t site_idx,
    const NProbeSiteRuntime *site,
    const NProbeInsnInfo *insns,
    uint32_t insn_count)
{
    size_t n = 0u;
    #define EMIT1(b) do { dst[n++] = (uint8_t)(b); } while (0)
    #define EMIT2(a,b) do { EMIT1(a); EMIT1(b); } while (0)
    #define EMIT3(a,b,c) do { EMIT1(a); EMIT1(b); EMIT1(c); } while (0)
    #define EMIT4(a,b,c,d) do { EMIT1(a); EMIT1(b); EMIT1(c); EMIT1(d); } while (0)
    #define EMITU32(v) do { uint32_t _v = (uint32_t)(v); memcpy(dst + n, &_v, 4u); n += 4u; } while (0)
    #define EMITU64(v) do { uint64_t _v = (uint64_t)(v); memcpy(dst + n, &_v, 8u); n += 8u; } while (0)

    // pushfq
    EMIT1(0x9C);
    // push r15..r8
    EMIT2(0x41, 0x57); EMIT2(0x41, 0x56); EMIT2(0x41, 0x55); EMIT2(0x41, 0x54);
    EMIT2(0x41, 0x53); EMIT2(0x41, 0x52); EMIT2(0x41, 0x51); EMIT2(0x41, 0x50);
    // push rdi, rsi, rbp, rsp, rbx, rdx, rcx, rax
    EMIT1(0x57); EMIT1(0x56); EMIT1(0x55); EMIT1(0x54);
    EMIT1(0x53); EMIT1(0x52); EMIT1(0x51); EMIT1(0x50);

    // mov rcx, rsp (arg1 = NProbeRegFrame*)
    EMIT3(0x48, 0x89, 0xE1);
    // mov rbp, rsp (preserve unaligned frame ptr across alignment)
    EMIT3(0x48, 0x89, 0xE5);
    // and rsp, -16
    EMIT4(0x48, 0x83, 0xE4, 0xF0);
    // sub rsp, 0x80 (32B shadow + 96B for xmm0..xmm5)
    EMIT4(0x48, 0x81, 0xEC, 0x80); EMIT3(0x00, 0x00, 0x00);

    // movaps [rsp+0x20..0x70], xmm0..xmm5
    EMIT4(0x0F, 0x29, 0x44, 0x24); EMIT1(0x20);
    EMIT4(0x0F, 0x29, 0x4C, 0x24); EMIT1(0x30);
    EMIT4(0x0F, 0x29, 0x54, 0x24); EMIT1(0x40);
    EMIT4(0x0F, 0x29, 0x5C, 0x24); EMIT1(0x50);
    EMIT4(0x0F, 0x29, 0x64, 0x24); EMIT1(0x60);
    EMIT4(0x0F, 0x29, 0x6C, 0x24); EMIT1(0x70);

    // mov r8, &g_nprobe.sites[site_idx].in_flight ; lock inc qword ptr [r8]
    EMIT2(0x49, 0xB8); EMITU64((uint64_t)(uintptr_t)&g_nprobe.sites[site_idx].in_flight);
    EMIT4(0xF0, 0x49, 0xFF, 0x00);

    // mov edx, site_idx ; mov rax, &nprobe_record_sample ; call rax
    EMIT1(0xBA); EMITU32(site_idx);
    EMIT2(0x48, 0xB8); EMITU64((uint64_t)(uintptr_t)&nprobe_record_sample);
    EMIT2(0xFF, 0xD0);

    // mov r8, &g_nprobe.sites[site_idx].in_flight ; lock dec qword ptr [r8]
    EMIT2(0x49, 0xB8); EMITU64((uint64_t)(uintptr_t)&g_nprobe.sites[site_idx].in_flight);
    EMIT4(0xF0, 0x49, 0xFF, 0x08);

    // movaps xmm5..xmm0, [rsp+0x70..0x20]
    EMIT4(0x0F, 0x28, 0x6C, 0x24); EMIT1(0x70);
    EMIT4(0x0F, 0x28, 0x64, 0x24); EMIT1(0x60);
    EMIT4(0x0F, 0x28, 0x5C, 0x24); EMIT1(0x50);
    EMIT4(0x0F, 0x28, 0x54, 0x24); EMIT1(0x40);
    EMIT4(0x0F, 0x28, 0x4C, 0x24); EMIT1(0x30);
    EMIT4(0x0F, 0x28, 0x44, 0x24); EMIT1(0x20);

    // mov rsp, rbp
    EMIT3(0x48, 0x89, 0xEC);

    // pop rax, rcx, rdx, rbx; add rsp, 8 (skip rsp slot); pop rbp, rsi, rdi, r8..r15; popfq
    EMIT1(0x58); EMIT1(0x59); EMIT1(0x5A); EMIT1(0x5B);
    EMIT4(0x48, 0x83, 0xC4, 0x08);
    EMIT1(0x5D); EMIT1(0x5E); EMIT1(0x5F);
    EMIT2(0x41, 0x58); EMIT2(0x41, 0x59); EMIT2(0x41, 0x5A); EMIT2(0x41, 0x5B);
    EMIT2(0x41, 0x5C); EMIT2(0x41, 0x5D); EMIT2(0x41, 0x5E); EMIT2(0x41, 0x5F);
    EMIT1(0x9D);

    // Emit relocated stolen original instructions
    size_t src_off = 0u;
    int ended_with_jmp = 0;
    for (uint32_t i = 0; i < insn_count; ++i) {
        const NProbeInsnInfo *ii = &insns[i];
        size_t dst_insn_off = n;
        memcpy(dst + n, site->orig_bytes + src_off, ii->len);
        n += ii->len;

        if (ii->has_rip_rel) {
            int32_t orig_disp = 0;
            memcpy(&orig_disp, site->orig_bytes + src_off + ii->rip_disp_off, 4u);
            intptr_t abs_target = (intptr_t)(site->site_addr + src_off + ii->len) + (intptr_t)orig_disp;
            intptr_t new_disp = abs_target - (intptr_t)(dst + dst_insn_off + ii->len);
            if (new_disp < INT32_MIN || new_disp > INT32_MAX) return 0u;
            int32_t d32 = (int32_t)new_disp;
            memcpy(dst + dst_insn_off + ii->rip_disp_off, &d32, 4u);
        } else if (ii->is_jmp_rel32) {
            size_t rel_off = (size_t)ii->len - 4u;
            int32_t orig_rel = 0;
            memcpy(&orig_rel, site->orig_bytes + src_off + rel_off, 4u);
            intptr_t abs_target = (intptr_t)(site->site_addr + src_off + ii->len) + (intptr_t)orig_rel;
            intptr_t new_rel = abs_target - (intptr_t)(dst + dst_insn_off + ii->len);
            if (new_rel >= INT32_MIN && new_rel <= INT32_MAX) {
                int32_t r32 = (int32_t)new_rel;
                memcpy(dst + dst_insn_off + rel_off, &r32, 4u);
            } else {
                // Rewrite E9 rel32 into 14-byte absolute jump (zero register clobber)
                n = dst_insn_off;
                EMIT2(0xFF, 0x25);
                EMITU32(0u);
                EMITU64((uint64_t)(uintptr_t)abs_target);
            }
            ended_with_jmp = 1;
        }
        src_off += ii->len;
    }

    if (!ended_with_jmp) {
        // jmp rel32 back to site_addr + stolen_len (or 14-byte FF 25 abs jmp for far caves)
        intptr_t ret_addr = (intptr_t)(site->site_addr + site->stolen_len);
        intptr_t rel = ret_addr - (intptr_t)(dst + n + 5u);
        if (rel >= INT32_MIN && rel <= INT32_MAX) {
            EMIT1(0xE9);
            EMITU32((int32_t)rel);
        } else {
            EMIT2(0xFF, 0x25);
            EMITU32(0u);
            EMITU64((uint64_t)(uintptr_t)ret_addr);
        }
    }

    #undef EMIT1
    #undef EMIT2
    #undef EMIT3
    #undef EMIT4
    #undef EMITU32
    #undef EMITU64
    return n;
}

// -----------------------------------------------------------------------------
// JSON formatting helpers
// -----------------------------------------------------------------------------

static const char *const kNProbeBucketNames[NPROBE_HIST_BUCKETS] = {
    "<0", "0", "1", "2", "3", "4", "5", "6", "7", "8",
    "9..15", "16..31", "32..63", "64..127", "128..255", "256..511",
    "512..1023", "1024..2047", "2048..4095", "4096..16383",
    "16384..65535", "65536..1048575", ">=1048576", "bad_ptr"
};

static const char *nprobe_reg_name(uint8_t idx) {
    static const char *const kNames[16] = {
        "rax","rcx","rdx","rbx","rsp","rbp","rsi","rdi",
        "r8","r9","r10","r11","r12","r13","r14","r15"
    };
    return kNames[idx & 15u];
}

static const char *nprobe_valtype_name(uint8_t vt) {
    switch (vt) {
        case NPROBE_VAL_U64: return "u64";
        case NPROBE_VAL_I64: return "i64";
        case NPROBE_VAL_U32: return "u32";
        case NPROBE_VAL_I32: return "i32";
        case NPROBE_VAL_U16: return "u16";
        case NPROBE_VAL_I16: return "i16";
        case NPROBE_VAL_U8:  return "u8";
        case NPROBE_VAL_I8:  return "i8";
        case NPROBE_VAL_F32: return "f32";
        default:             return "u64";
    }
}

static void nprobe_bytes_to_hex(const uint8_t *buf, uint32_t len, char *out, size_t out_cap) {
    static const char hex[] = "0123456789ABCDEF";
    size_t pos = 0u;
    for (uint32_t i = 0; i < len && pos + 3u < out_cap; ++i) {
        if (i > 0u) out[pos++] = ' ';
        out[pos++] = hex[(buf[i] >> 4) & 0xFu];
        out[pos++] = hex[buf[i] & 0xFu];
    }
    out[pos] = '\0';
}

#define NP_JW_INIT(w, cap) jw_init_heap(&(w), (cap))
#define NP_JW_PUTS(w, s)   jw_puts(&(w), (s))
#define NP_JW_PRINTF(w, ...) jw_printf(&(w), __VA_ARGS__)
#define NP_JW_STR(w, s)    jw_json_str_n(&(w), (s), 1024u)

static char *nprobe_build_state_json(int is_active, const char *error_msg) {
    JsonWriter jb;
    NP_JW_INIT(jb, 16384u);
    int64_t now = qpc_now();
    int64_t end = is_active ? now : g_nprobe.stop_qpc;
    double dur_ms = (g_nprobe.start_qpc > 0 && end >= g_nprobe.start_qpc && g_qpc_freq > 0)
        ? ((double)(end - g_nprobe.start_qpc) * 1000.0 / (double)g_qpc_freq)
        : 0.0;
    double dur_sec = dur_ms > 0.0 ? (dur_ms / 1000.0) : 0.0;

    NP_JW_PUTS(jb, "{");
    NP_JW_PRINTF(jb, "\"active\":%s,", is_active ? "true" : "false");
    NP_JW_PRINTF(jb, "\"site_count\":%u,", g_nprobe.site_count);
    NP_JW_PRINTF(jb, "\"duration_ms\":%.3f,", dur_ms);
    if (error_msg && error_msg[0]) {
        NP_JW_PUTS(jb, "\"error\":");
        NP_JW_STR(jb, error_msg);
        NP_JW_PUTS(jb, ",");
    } else {
        NP_JW_PUTS(jb, "\"error\":null,");
    }

    NP_JW_PUTS(jb, "\"sites\":[");
    for (uint32_t i = 0; i < g_nprobe.site_count; ++i) {
        const NProbeSiteRuntime *s = &g_nprobe.sites[i];
        if (i > 0u) NP_JW_PUTS(jb, ",");

        uint64_t calls = (uint64_t)InterlockedCompareExchange64((volatile LONG64 *)&s->total_calls, 0, 0);
        uint64_t sampled = (uint64_t)InterlockedCompareExchange64((volatile LONG64 *)&s->sampled_count, 0, 0);
        uint64_t bad_ptr = (uint64_t)InterlockedCompareExchange64((volatile LONG64 *)&s->bad_ptr_count, 0, 0);
        int64_t sum_s = (int64_t)InterlockedCompareExchange64((volatile LONG64 *)&s->sum_signed, 0, 0);
        int64_t min_s = (int64_t)InterlockedCompareExchange64((volatile LONG64 *)&s->min_signed, 0, 0);
        int64_t max_s = (int64_t)InterlockedCompareExchange64((volatile LONG64 *)&s->max_signed, 0, 0);
        int has_mm = (InterlockedCompareExchange((volatile LONG *)&s->has_minmax, 0, 0) != 0);
        double cps = (dur_sec > 0.0001) ? ((double)calls / dur_sec) : 0.0;

        char orig_hex[NPROBE_MAX_STOLEN * 3u + 4u];
        nprobe_bytes_to_hex(s->orig_bytes, s->stolen_len, orig_hex, sizeof(orig_hex));

        NP_JW_PUTS(jb, "{");
        NP_JW_PUTS(jb, "\"label\":"); NP_JW_STR(jb, s->cfg.label); NP_JW_PUTS(jb, ",");
        NP_JW_PUTS(jb, "\"module\":"); NP_JW_STR(jb, s->cfg.module_name); NP_JW_PUTS(jb, ",");
        NP_JW_PRINTF(jb, "\"rva\":\"0x%llX\",", (unsigned long long)s->cfg.rva);
        NP_JW_PRINTF(jb, "\"address\":\"0x%llX\",", (unsigned long long)(uintptr_t)s->site_addr);
        NP_JW_PRINTF(jb, "\"cave\":\"0x%llX\",", (unsigned long long)(uintptr_t)s->cave_entry);
        NP_JW_PRINTF(jb, "\"stolen_len\":%u,", s->stolen_len);
        NP_JW_PRINTF(jb, "\"far_cave\":%s,", s->is_far_cave ? "true" : "false");
        NP_JW_PUTS(jb, "\"orig_bytes\":"); NP_JW_STR(jb, orig_hex); NP_JW_PUTS(jb, ",");
        NP_JW_PRINTF(jb, "\"sample_kind\":%u,", (unsigned)s->cfg.sample_kind);
        NP_JW_PUTS(jb, "\"reg\":"); NP_JW_STR(jb, nprobe_reg_name(s->cfg.reg_index)); NP_JW_PUTS(jb, ",");
        NP_JW_PUTS(jb, "\"value_type\":"); NP_JW_STR(jb, nprobe_valtype_name(s->cfg.value_type)); NP_JW_PUTS(jb, ",");
        NP_JW_PRINTF(jb, "\"is_retaddr\":%s,", (s->cfg.flags & NPROBE_FLAG_RETADDR) ? "true" : "false");
        NP_JW_PRINTF(jb, "\"calls\":%llu,", (unsigned long long)calls);
        NP_JW_PRINTF(jb, "\"calls_per_sec\":%.1f,", cps);
        NP_JW_PRINTF(jb, "\"sampled\":%llu,", (unsigned long long)sampled);
        NP_JW_PRINTF(jb, "\"bad_ptr\":%llu,", (unsigned long long)bad_ptr);

        if (has_mm && sampled > 0ULL && s->cfg.value_type != NPROBE_VAL_F32 && !(s->cfg.flags & NPROBE_FLAG_RETADDR)) {
            NP_JW_PRINTF(jb, "\"min\":%lld,\"max\":%lld,\"mean\":%.3f,",
                (long long)min_s, (long long)max_s, (double)sum_s / (double)sampled);
        } else {
            NP_JW_PUTS(jb, "\"min\":null,\"max\":null,\"mean\":null,");
        }

        // Histogram (only non-zero buckets)
        NP_JW_PUTS(jb, "\"histogram\":{");
        int first_b = 1;
        for (uint32_t b = 0; b < NPROBE_HIST_BUCKETS; ++b) {
            uint64_t hc = (uint64_t)InterlockedCompareExchange64((volatile LONG64 *)&s->hist[b], 0, 0);
            if (hc == 0ULL) continue;
            if (!first_b) NP_JW_PUTS(jb, ",");
            first_b = 0;
            NP_JW_PRINTF(jb, "\"%s\":%llu", kNProbeBucketNames[b], (unsigned long long)hc);
        }
        NP_JW_PUTS(jb, "},");

        // Top distinct values sorted descending
        struct { uint64_t val; uint64_t cnt; } tv[NPROBE_TOP_SLOTS];
        uint32_t tv_n = 0u;
        for (uint32_t k = 0; k < NPROBE_TOP_SLOTS; ++k) {
            if (InterlockedCompareExchange((volatile LONG *)&s->top[k].state, 0, 0) == 2) {
                uint64_t c = (uint64_t)InterlockedCompareExchange64((volatile LONG64 *)&s->top[k].count, 0, 0);
                if (c > 0ULL) {
                    tv[tv_n].val = s->top[k].value;
                    tv[tv_n].cnt = c;
                    tv_n++;
                }
            }
        }
        for (uint32_t a = 0; a < tv_n; ++a) {
            for (uint32_t b = a + 1u; b < tv_n; ++b) {
                if (tv[b].cnt > tv[a].cnt) {
                    uint64_t vv = tv[a].val, cc = tv[a].cnt;
                    tv[a].val = tv[b].val; tv[a].cnt = tv[b].cnt;
                    tv[b].val = vv; tv[b].cnt = cc;
                }
            }
        }
        uint64_t overflow = (uint64_t)InterlockedCompareExchange64((volatile LONG64 *)&s->top_overflow, 0, 0);
        NP_JW_PRINTF(jb, "\"top_overflow\":%llu,\"top_values\":[", (unsigned long long)overflow);
        for (uint32_t k = 0; k < tv_n; ++k) {
            if (k > 0u) NP_JW_PUTS(jb, ",");
            if (s->cfg.value_type == NPROBE_VAL_F32) {
                uint32_t bits = (uint32_t)(tv[k].val & 0xFFFFFFFFu);
                float fv = 0.0f;
                memcpy(&fv, &bits, 4u);
                if (isnan(fv) || isinf(fv)) {
                    NP_JW_PRINTF(jb, "{\"raw_hex\":\"0x%08X\",\"float\":null,\"count\":%llu}", bits, (unsigned long long)tv[k].cnt);
                } else {
                    NP_JW_PRINTF(jb, "{\"raw_hex\":\"0x%08X\",\"float\":%.6g,\"count\":%llu}", bits, (double)fv, (unsigned long long)tv[k].cnt);
                }
            } else if ((s->cfg.flags & NPROBE_FLAG_RETADDR) != 0u || s->cfg.value_type == NPROBE_VAL_U64) {
                NP_JW_PRINTF(jb, "{\"value\":%llu,\"hex\":\"0x%llX\",\"count\":%llu}",
                    (unsigned long long)tv[k].val, (unsigned long long)tv[k].val, (unsigned long long)tv[k].cnt);
            } else {
                NP_JW_PRINTF(jb, "{\"value\":%lld,\"hex\":\"0x%llX\",\"count\":%llu}",
                    (long long)(int64_t)tv[k].val, (unsigned long long)tv[k].val, (unsigned long long)tv[k].cnt);
            }
        }
        NP_JW_PUTS(jb, "],");

        // Per-thread counts sorted descending
        struct { uint32_t tid; uint64_t cnt; } td[NPROBE_TID_SLOTS];
        uint32_t td_n = 0u;
        for (uint32_t k = 0; k < NPROBE_TID_SLOTS; ++k) {
            if (InterlockedCompareExchange((volatile LONG *)&s->tids[k].state, 0, 0) == 2) {
                uint64_t c = (uint64_t)InterlockedCompareExchange64((volatile LONG64 *)&s->tids[k].count, 0, 0);
                if (c > 0ULL) {
                    td[td_n].tid = s->tids[k].tid;
                    td[td_n].cnt = c;
                    td_n++;
                }
            }
        }
        for (uint32_t a = 0; a < td_n; ++a) {
            for (uint32_t b = a + 1u; b < td_n; ++b) {
                if (td[b].cnt > td[a].cnt) {
                    uint32_t tt = td[a].tid; uint64_t cc = td[a].cnt;
                    td[a].tid = td[b].tid; td[a].cnt = td[b].cnt;
                    td[b].tid = tt; td[b].cnt = cc;
                }
            }
        }
        NP_JW_PUTS(jb, "\"threads\":[");
        for (uint32_t k = 0; k < td_n; ++k) {
            if (k > 0u) NP_JW_PUTS(jb, ",");
            NP_JW_PRINTF(jb, "{\"tid\":%u,\"calls\":%llu}", td[k].tid, (unsigned long long)td[k].cnt);
        }
        NP_JW_PUTS(jb, "]}");
    }
    NP_JW_PUTS(jb, "]}");
    if (jb.err) {
        free(jb.buf);
        return NULL;
    }
    return jb.buf;
}

// -----------------------------------------------------------------------------
// Public Exports
// -----------------------------------------------------------------------------

ODT_EXPORT int32_t OdtNProbe_IsActive(void) {
    return (InterlockedCompareExchange(&g_nprobe.active, 0, 0) != 0) ? 1 : 0;
}

ODT_EXPORT int32_t OdtNProbe_PeekMemory(
    const char *module_utf8,
    uint64_t rva_or_addr,
    const int64_t *chain_offsets,
    uint32_t chain_len,
    uint32_t read_bytes,
    char **out_json)
{
    if (!out_json) return -1;
    *out_json = NULL;

    if (read_bytes == 0u) read_bytes = 64u;
    if (read_bytes > 256u) read_bytes = 256u;
    if (!chain_offsets) chain_len = 0u;
    if (chain_len > 16u) chain_len = 16u;

    uint64_t mod_base = 0ULL;
    uint64_t cur_addr = rva_or_addr;
    if (module_utf8 && module_utf8[0]) {
        HMODULE hm = GetModuleHandleA(module_utf8);
        if (!hm) {
            JsonWriter jb; NP_JW_INIT(jb, 256u);
            NP_JW_PUTS(jb, "{\"ok\":false,\"error\":");
            char msg[160];
            snprintf(msg, sizeof(msg), "Module not loaded: %s", module_utf8);
            NP_JW_STR(jb, msg);
            NP_JW_PUTS(jb, "}");
            if (jb.err) { free(jb.buf); return -5; }
            *out_json = jb.buf;
            return -2;
        }
        mod_base = (uint64_t)(uintptr_t)hm;
        cur_addr = mod_base + rva_or_addr;
    }

    HANDLE self = GetCurrentProcess();
    uint64_t chain_steps[17];
    uint32_t steps_taken = 0u;
    chain_steps[steps_taken++] = cur_addr;

    for (uint32_t i = 0; i < chain_len; ++i) {
        uint64_t ptr_val = 0ULL;
        SIZE_T got = 0;
        if (!nprobe_is_plausible_user_ptr(cur_addr) ||
            !ReadProcessMemory(self, (LPCVOID)(uintptr_t)cur_addr, &ptr_val, 8u, &got) ||
            got != 8u)
        {
            JsonWriter jb; NP_JW_INIT(jb, 512u);
            NP_JW_PRINTF(jb, "{\"ok\":false,\"error\":\"Pointer chain read failed at step %u (addr 0x%llX)\",\"failed_step\":%u,\"failed_address\":\"0x%llX\"}",
                i, (unsigned long long)cur_addr, i, (unsigned long long)cur_addr);
            if (jb.err) { free(jb.buf); return -5; }
            *out_json = jb.buf;
            return -3;
        }
        cur_addr = ptr_val + (uint64_t)chain_offsets[i];
        chain_steps[steps_taken++] = cur_addr;
    }

    uint8_t buf[256];
    memset(buf, 0, sizeof(buf));
    SIZE_T got_bytes = 0;
    if (!nprobe_is_plausible_user_ptr(cur_addr) ||
        !ReadProcessMemory(self, (LPCVOID)(uintptr_t)cur_addr, buf, read_bytes, &got_bytes) ||
        got_bytes == 0u)
    {
        JsonWriter jb; NP_JW_INIT(jb, 512u);
        NP_JW_PRINTF(jb, "{\"ok\":false,\"error\":\"Memory read failed at 0x%llX (unmapped or protected)\",\"address\":\"0x%llX\"}",
            (unsigned long long)cur_addr, (unsigned long long)cur_addr);
        if (jb.err) { free(jb.buf); return -5; }
        *out_json = jb.buf;
        return -4;
    }

    char hex_str[256u * 3u + 4u];
    nprobe_bytes_to_hex(buf, (uint32_t)got_bytes, hex_str, sizeof(hex_str));

    // Preview x64 instruction boundary >= 5 bytes for code addresses
    uint32_t auto_len = 0u;
    int probeable = 1;
    uint32_t insn_count = 0u;
    size_t pos = 0u;
    while (pos < 5u && pos < got_bytes && insn_count < 8u) {
        NProbeInsnInfo ii = nprobe_decode_insn(buf + pos, got_bytes - pos);
        if (!ii.valid || ii.is_unsafe_ctrl || (ii.is_jmp_rel32 && pos > 0u)) {
            probeable = 0;
            break;
        }
        pos += ii.len;
        insn_count++;
    }
    if (pos >= 5u && pos <= NPROBE_MAX_STOLEN && probeable) auto_len = (uint32_t)pos;
    else probeable = 0;

    uint32_t u32_v = 0; int32_t i32_v = 0; uint64_t u64_v = 0; int64_t i64_v = 0; float f32_v = 0.0f;
    if (got_bytes >= 4u) { memcpy(&u32_v, buf, 4u); memcpy(&i32_v, buf, 4u); memcpy(&f32_v, buf, 4u); }
    if (got_bytes >= 8u) { memcpy(&u64_v, buf, 8u); memcpy(&i64_v, buf, 8u); }

    JsonWriter jb;
    NP_JW_INIT(jb, 2048u);
    NP_JW_PUTS(jb, "{\"ok\":true,");
    if (module_utf8 && module_utf8[0]) {
        NP_JW_PUTS(jb, "\"module\":"); NP_JW_STR(jb, module_utf8); NP_JW_PUTS(jb, ",");
        NP_JW_PRINTF(jb, "\"module_base\":\"0x%llX\",\"rva\":\"0x%llX\",",
            (unsigned long long)mod_base, (unsigned long long)rva_or_addr);
    }
    NP_JW_PRINTF(jb, "\"address\":\"0x%llX\",\"bytes_read\":%u,", (unsigned long long)cur_addr, (unsigned)got_bytes);
    NP_JW_PUTS(jb, "\"chain\":[");
    for (uint32_t i = 0; i < steps_taken; ++i) {
        if (i > 0u) NP_JW_PUTS(jb, ",");
        NP_JW_PRINTF(jb, "\"0x%llX\"", (unsigned long long)chain_steps[i]);
    }
    NP_JW_PUTS(jb, "],\"hex\":");
    NP_JW_STR(jb, hex_str);
    NP_JW_PRINTF(jb, ",\"decoded\":{\"u8\":%u,\"i32\":%d,\"u32\":%u,\"i64\":%lld,\"u64\":%llu,\"ptr\":\"0x%llX\",",
        (unsigned)buf[0], i32_v, u32_v, (long long)i64_v, (unsigned long long)u64_v, (unsigned long long)u64_v);
    if (isnan(f32_v) || isinf(f32_v)) NP_JW_PUTS(jb, "\"f32\":null},");
    else NP_JW_PRINTF(jb, "\"f32\":%.6g},", (double)f32_v);
    NP_JW_PRINTF(jb, "\"code_preview\":{\"auto_patch_len\":%u,\"probeable\":%s,\"starts_with_jmp\":%s}}",
        auto_len, probeable ? "true" : "false", (buf[0] == 0xE9u || buf[0] == 0xEBu) ? "true" : "false");
    if (jb.err) {
        free(jb.buf);
        return -5;
    }

    *out_json = jb.buf;
    return 0;
}

ODT_EXPORT int32_t OdtNProbe_Start(
    const OdtNProbeSiteConfig *sites,
    uint32_t site_count,
    char **out_json)
{
    if (!out_json) return -1;
    *out_json = NULL;
    if (!sites || site_count == 0u || site_count > NPROBE_MAX_SITES) {
        JsonWriter jb; NP_JW_INIT(jb, 128u);
        NP_JW_PUTS(jb, "{\"active\":false,\"error\":\"site_count must be between 1 and 8\"}");
        if (jb.err) { free(jb.buf); return -1; }
        *out_json = jb.buf;
        return -1;
    }

    if (g_qpc_freq == 0) {
        LARGE_INTEGER f;
        QueryPerformanceFrequency(&f);
        g_qpc_freq = f.QuadPart > 0 ? f.QuadPart : 10000000LL;
    }

    AcquireSRWLockExclusive(&g_nprobe.lock);
    LONG cur_active = InterlockedCompareExchange(&g_nprobe.active, 0, 0);
    if (cur_active != 0) {
        ReleaseSRWLockExclusive(&g_nprobe.lock);
        JsonWriter jb; NP_JW_INIT(jb, 160u);
        if (cur_active == 2) {
            NP_JW_PUTS(jb, "{\"active\":true,\"error\":\"Previous native probe failed to revert; retry OdtNProbe_Stop before starting a new probe.\"}");
        } else {
            NP_JW_PUTS(jb, "{\"active\":true,\"error\":\"A native probe is already active; stop it first.\"}");
        }
        if (jb.err) { free(jb.buf); return -2; }
        *out_json = jb.buf;
        return -2;
    }

    memset(g_nprobe.sites, 0, sizeof(g_nprobe.sites));
    g_nprobe.site_count = 0u;
    g_nprobe.cave_alloc_count = 0u;
    g_nprobe.start_qpc = 0;
    g_nprobe.stop_qpc = 0;

    char err_buf[256];
    err_buf[0] = '\0';

    NProbeInsnInfo decoded_insns[NPROBE_MAX_SITES][16];
    uint32_t decoded_counts[NPROBE_MAX_SITES];
    uint8_t peek_bufs[NPROBE_MAX_SITES][NPROBE_MAX_EXPECTED];
    SIZE_T peek_lens[NPROBE_MAX_SITES];
    memset(decoded_counts, 0, sizeof(decoded_counts));
    memset(peek_bufs, 0, sizeof(peek_bufs));
    memset(peek_lens, 0, sizeof(peek_lens));

    // Phase 1: Resolve, validate, and decode every site BEFORE mutating any code.
    HANDLE self = GetCurrentProcess();
    for (uint32_t i = 0; i < site_count; ++i) {
        NProbeSiteRuntime *rt = &g_nprobe.sites[i];
        rt->cfg = sites[i];
        rt->cfg.label[sizeof(rt->cfg.label) - 1u] = '\0';
        rt->cfg.module_name[sizeof(rt->cfg.module_name) - 1u] = '\0';
        rt->min_signed = INT64_MAX;
        rt->max_signed = INT64_MIN;
        if (!rt->cfg.label[0]) {
            snprintf(rt->cfg.label, sizeof(rt->cfg.label), "site_%u", i);
        }

        uint64_t addr = rt->cfg.rva;
        if (rt->cfg.module_name[0]) {
            HMODULE hm = GetModuleHandleA(rt->cfg.module_name);
            if (!hm) {
                snprintf(err_buf, sizeof(err_buf), "Site '%s': module '%s' is not loaded", rt->cfg.label, rt->cfg.module_name);
                goto fail_cleanup;
            }
            rt->module_base = (uint64_t)(uintptr_t)hm;
            addr = rt->module_base + rt->cfg.rva;
        }
        if (!nprobe_is_plausible_user_ptr(addr)) {
            snprintf(err_buf, sizeof(err_buf), "Site '%s': invalid target address 0x%llX", rt->cfg.label, (unsigned long long)addr);
            goto fail_cleanup;
        }
        rt->site_addr = (uint8_t *)(uintptr_t)addr;

        // Check overlap with previous sites
        for (uint32_t j = 0; j < i; ++j) {
            uintptr_t a0 = (uintptr_t)rt->site_addr;
            uintptr_t b0 = (uintptr_t)g_nprobe.sites[j].site_addr;
            if (a0 < b0 + NPROBE_MAX_STOLEN && b0 < a0 + NPROBE_MAX_STOLEN) {
                snprintf(err_buf, sizeof(err_buf), "Site '%s' overlaps or is too close to site '%s'", rt->cfg.label, g_nprobe.sites[j].cfg.label);
                goto fail_cleanup;
            }
        }

        uint8_t *peek = peek_bufs[i];
        SIZE_T got = 0;
        if (!ReadProcessMemory(self, rt->site_addr, peek, NPROBE_MAX_EXPECTED, &got) || got < 5u) {
            snprintf(err_buf, sizeof(err_buf), "Site '%s': target 0x%llX is not readable", rt->cfg.label, (unsigned long long)addr);
            goto fail_cleanup;
        }
        peek_lens[i] = got;

        // Verify expected bytes if specified
        if (rt->cfg.expected_len > 0u) {
            uint32_t elen = rt->cfg.expected_len;
            if (elen > NPROBE_MAX_EXPECTED || elen > got) {
                snprintf(err_buf, sizeof(err_buf), "Site '%s': expected_len %u out of range", rt->cfg.label, elen);
                goto fail_cleanup;
            }
            if (memcmp(peek, rt->cfg.expected_bytes, elen) != 0) {
                char act_hex[NPROBE_MAX_EXPECTED * 3u + 4u];
                nprobe_bytes_to_hex(peek, elen, act_hex, sizeof(act_hex));
                snprintf(err_buf, sizeof(err_buf), "Site '%s': expected bytes mismatch (actual: %s)", rt->cfg.label, act_hex);
                goto fail_cleanup;
            }
        }

        // Reject already-hooked sites (E9/EB/CC) unless explicitly permitted for E9
        if (peek[0] == 0xCCu || peek[0] == 0xEBu ||
            (peek[0] == 0xE9u && !(rt->cfg.flags & NPROBE_FLAG_ALLOW_JMP))) {
            snprintf(err_buf, sizeof(err_buf),
                "Site '%s': starts with 0x%02X (already hooked or breakpoint); disable conflicting patch or set allow_jmp_entry=true",
                rt->cfg.label, (unsigned)peek[0]);
            goto fail_cleanup;
        }

        // Decode instructions until >= target_min_len (5 or explicit patch_len)
        uint32_t target_len = (rt->cfg.patch_len >= 5u) ? rt->cfg.patch_len : 5u;
        if (target_len > NPROBE_MAX_STOLEN) {
            snprintf(err_buf, sizeof(err_buf), "Site '%s': patch_len %u exceeds max %u", rt->cfg.label, target_len, NPROBE_MAX_STOLEN);
            goto fail_cleanup;
        }

        size_t pos = 0u;
        uint32_t ic = 0u;
        while (pos < target_len && ic < 16u) {
            NProbeInsnInfo ii = nprobe_decode_insn(peek + pos, got - pos);
            if (!ii.valid) {
                char act_hex[32];
                nprobe_bytes_to_hex(peek + pos, (uint32_t)((got - pos) > 8u ? 8u : (got - pos)), act_hex, sizeof(act_hex));
                snprintf(err_buf, sizeof(err_buf), "Site '%s': unsupported x64 opcode at +%u (%s)", rt->cfg.label, (unsigned)pos, act_hex);
                goto fail_cleanup;
            }
            if (ii.is_unsafe_ctrl) {
                snprintf(err_buf, sizeof(err_buf), "Site '%s': stolen bytes contain CALL/RET/branch at +%u (fail-closed)", rt->cfg.label, (unsigned)pos);
                goto fail_cleanup;
            }
            if (ii.is_jmp_rel32) {
                if (pos > 0u) {
                    snprintf(err_buf, sizeof(err_buf), "Site '%s': mid-sequence JMP at +%u (fail-closed)", rt->cfg.label, (unsigned)pos);
                    goto fail_cleanup;
                }
                if (!(rt->cfg.flags & NPROBE_FLAG_ALLOW_JMP)) {
                    snprintf(err_buf, sizeof(err_buf), "Site '%s': entry instruction is JMP rel32 (already hooked); set allow_jmp_entry=true to chain", rt->cfg.label);
                    goto fail_cleanup;
                }
            }
            decoded_insns[i][ic++] = ii;
            pos += ii.len;
            if (ii.is_jmp_rel32) break;
        }

        if (rt->cfg.patch_len >= 5u && pos != rt->cfg.patch_len) {
            snprintf(err_buf, sizeof(err_buf), "Site '%s': explicit patch_len=%u splits an instruction (boundary=%u)",
                rt->cfg.label, rt->cfg.patch_len, (unsigned)pos);
            goto fail_cleanup;
        }
        if (pos < 5u || pos > NPROBE_MAX_STOLEN) {
            snprintf(err_buf, sizeof(err_buf), "Site '%s': decoded stolen_len=%u out of bounds [5..%u]",
                rt->cfg.label, (unsigned)pos, NPROBE_MAX_STOLEN);
            goto fail_cleanup;
        }

        rt->stolen_len = (uint32_t)pos;
        decoded_counts[i] = ic;
        memcpy(rt->orig_bytes, peek, rt->stolen_len);
    }

    // Phase 2: Allocate near-RIP RW cave pages (within +/-2046 MB), falling back to a 14-byte
    // FF 25 absolute jump into any 64-bit cave when +/-2 GB VA space is exhausted (e.g. low-VA DLLs).
    for (uint32_t i = 0; i < site_count; ++i) {
        NProbeSiteRuntime *rt = &g_nprobe.sites[i];
        uint8_t *alloc_base = NULL;
        int use_far_cave = 0;

#ifdef ODT_HANG_TEST
        int skip_near = g_nprobe_force_far_cave;
#else
        const int skip_near = 0;
#endif
        if (!skip_near) {
            for (uint32_t a = 0; a < g_nprobe.cave_alloc_count; ++a) {
                intptr_t d = (intptr_t)g_nprobe.cave_allocs[a] - (intptr_t)rt->site_addr;
                if (d >= -(intptr_t)0x70000000LL && d <= (intptr_t)0x70000000LL) {
                    alloc_base = g_nprobe.cave_allocs[a];
                    break;
                }
            }
            if (!alloc_base) {
                alloc_base = nprobe_alloc_near_rip((uintptr_t)rt->site_addr, 0x10000u);
                if (alloc_base) {
                    g_nprobe.cave_allocs[g_nprobe.cave_alloc_count] = alloc_base;
                    g_nprobe.cave_alloc_sizes[g_nprobe.cave_alloc_count] = 0x10000u;
                    g_nprobe.cave_alloc_count++;
                }
            }
        }

        if (!alloc_base) {
            // Near-RIP (+/-2 GB) exhausted: attempt fail-closed 14-byte FF 25 absolute-jump fallback.
            if (rt->cfg.patch_len >= 5u && rt->cfg.patch_len < 14u) {
                snprintf(err_buf, sizeof(err_buf),
                    "Site '%s': no free 64 KB cave within +/-2 GB and explicit patch_len=%u is < 14 bytes required for far-jump fallback",
                    rt->cfg.label, rt->cfg.patch_len);
                goto fail_cleanup;
            }
            uint32_t far_target_len = (rt->cfg.patch_len >= 14u) ? rt->cfg.patch_len : 14u;
            size_t far_pos = 0u;
            uint32_t far_ic = 0u;
            NProbeInsnInfo far_insns[16];
            const char *far_reason = NULL;
            while (far_pos < far_target_len && far_pos < peek_lens[i] && far_ic < 16u) {
                NProbeInsnInfo ii = nprobe_decode_insn(peek_bufs[i] + far_pos, peek_lens[i] - far_pos);
                if (!ii.valid) { far_reason = "unsupported opcode in first 14 bytes"; break; }
                if (ii.is_unsafe_ctrl) { far_reason = "CALL/RET/branch in first 14 bytes"; break; }
                if (ii.is_jmp_rel32) { far_reason = "JMP rel32 in first 14 bytes"; break; }
                if (ii.has_rip_rel) { far_reason = "RIP-relative instruction in first 14 bytes cannot relocate >2 GB"; break; }
                far_insns[far_ic++] = ii;
                far_pos += ii.len;
            }
            if (far_reason != NULL) {
                snprintf(err_buf, sizeof(err_buf),
                    "Site '%s': no free 64 KB cave within +/-2 GB and 14-byte far-jump fallback rejected (%s)",
                    rt->cfg.label, far_reason);
                goto fail_cleanup;
            }
            if (rt->cfg.patch_len >= 14u && far_pos != rt->cfg.patch_len) {
                snprintf(err_buf, sizeof(err_buf),
                    "Site '%s': explicit patch_len=%u splits an instruction (boundary=%u)",
                    rt->cfg.label, rt->cfg.patch_len, (unsigned)far_pos);
                goto fail_cleanup;
            }
            if (far_pos < 14u || far_pos > NPROBE_MAX_STOLEN) {
                snprintf(err_buf, sizeof(err_buf),
                    "Site '%s': no free 64 KB cave within +/-2 GB and 14-byte far-jump fallback decoded %u bytes (out of [14..%u])",
                    rt->cfg.label, (unsigned)far_pos, NPROBE_MAX_STOLEN);
                goto fail_cleanup;
            }

            // Re-check site overlap with expanded stolen_len
            for (uint32_t j = 0; j < site_count; ++j) {
                if (j == i) continue;
                uintptr_t a0 = (uintptr_t)rt->site_addr;
                uintptr_t b0 = (uintptr_t)g_nprobe.sites[j].site_addr;
                size_t jlen = g_nprobe.sites[j].stolen_len;
                if (a0 < b0 + jlen && b0 < a0 + far_pos) {
                    snprintf(err_buf, sizeof(err_buf),
                        "Site '%s' far-jump patch (%u B) overlaps site '%s'",
                        rt->cfg.label, (unsigned)far_pos, g_nprobe.sites[j].cfg.label);
                    goto fail_cleanup;
                }
            }

            if (g_nprobe.cave_alloc_count > 0u) {
                alloc_base = g_nprobe.cave_allocs[0];
            } else {
                alloc_base = (uint8_t *)VirtualAlloc(NULL, 0x10000u, MEM_RESERVE | MEM_COMMIT, PAGE_READWRITE);
                if (!alloc_base) {
                    snprintf(err_buf, sizeof(err_buf), "Site '%s': failed to allocate far cave (err=%lu)", rt->cfg.label, (unsigned long)GetLastError());
                    goto fail_cleanup;
                }
                g_nprobe.cave_allocs[g_nprobe.cave_alloc_count] = alloc_base;
                g_nprobe.cave_alloc_sizes[g_nprobe.cave_alloc_count] = 0x10000u;
                g_nprobe.cave_alloc_count++;
            }

            rt->stolen_len = (uint32_t)far_pos;
            rt->is_far_cave = 1u;
            decoded_counts[i] = far_ic;
            memcpy(decoded_insns[i], far_insns, far_ic * sizeof(NProbeInsnInfo));
            memcpy(rt->orig_bytes, peek_bufs[i], far_pos);
            use_far_cave = 1;
        }

        rt->cave_base = alloc_base;
        rt->cave_entry = alloc_base + ((size_t)i * NPROBE_CAVE_STRIDE);
        size_t emitted = nprobe_emit_trampoline(rt->cave_entry, i, rt, decoded_insns[i], decoded_counts[i]);
        if (emitted == 0u || emitted > NPROBE_CAVE_STRIDE) {
            snprintf(err_buf, sizeof(err_buf), "Site '%s': failed to emit/relocate trampoline (len=%u)", rt->cfg.label, (unsigned)emitted);
            goto fail_cleanup;
        }
        rt->cave_size = emitted;

        if (!use_far_cave) {
            // Build E9 rel32 + NOP pad
            intptr_t rel = (intptr_t)rt->cave_entry - (intptr_t)(rt->site_addr + 5u);
            if (rel < INT32_MIN || rel > INT32_MAX) {
                snprintf(err_buf, sizeof(err_buf), "Site '%s': cave rel32 overflow", rt->cfg.label);
                goto fail_cleanup;
            }
            rt->patch_bytes[0] = 0xE9u;
            int32_t r32 = (int32_t)rel;
            memcpy(rt->patch_bytes + 1u, &r32, 4u);
            for (uint32_t k = 5u; k < rt->stolen_len; ++k) rt->patch_bytes[k] = 0x90u;
        } else {
            // Build 14-byte FF 25 00 00 00 00 <u64 cave_entry> + NOP pad (zero register clobber)
            rt->patch_bytes[0] = 0xFFu;
            rt->patch_bytes[1] = 0x25u;
            uint32_t zero32 = 0u;
            memcpy(rt->patch_bytes + 2u, &zero32, 4u);
            uint64_t target64 = (uint64_t)(uintptr_t)rt->cave_entry;
            memcpy(rt->patch_bytes + 6u, &target64, 8u);
            for (uint32_t k = 14u; k < rt->stolen_len; ++k) rt->patch_bytes[k] = 0x90u;
        }
    }

    // Lock all cave pages PAGE_EXECUTE_READ (W^X)
    for (uint32_t a = 0; a < g_nprobe.cave_alloc_count; ++a) {
        DWORD oldp = 0;
        if (!VirtualProtect(g_nprobe.cave_allocs[a], g_nprobe.cave_alloc_sizes[a], PAGE_EXECUTE_READ, &oldp)) {
            snprintf(err_buf, sizeof(err_buf), "Failed to lock cave page RX (err=%lu)", (unsigned long)GetLastError());
            goto fail_cleanup;
        }
        FlushInstructionCache(self, g_nprobe.cave_allocs[a], g_nprobe.cave_alloc_sizes[a]);
    }

    // Phase 3: Atomic stop-the-world batch apply
    g_nprobe.site_count = site_count;
    g_nprobe.start_qpc = qpc_now();

    NProbePatchOp ops[NPROBE_MAX_SITES];
    for (uint32_t i = 0; i < site_count; ++i) {
        ops[i].target = g_nprobe.sites[i].site_addr;
        ops[i].bytes  = g_nprobe.sites[i].patch_bytes;
        ops[i].len    = g_nprobe.sites[i].stolen_len;
    }

    if (!nprobe_stw_execute(ops, site_count, NULL, 0u)) {
        g_nprobe.site_count = 0u;
        snprintf(err_buf, sizeof(err_buf), "Stop-the-world patch apply failed (thread RIP conflict or VirtualProtect error)");
        goto fail_cleanup;
    }

    InterlockedExchange(&g_nprobe.active, 1);
    *out_json = nprobe_build_state_json(1, NULL);
    ReleaseSRWLockExclusive(&g_nprobe.lock);
    return 0;

fail_cleanup:
    for (uint32_t a = 0; a < g_nprobe.cave_alloc_count; ++a) {
        if (g_nprobe.cave_allocs[a]) VirtualFree(g_nprobe.cave_allocs[a], 0, MEM_RELEASE);
    }
    g_nprobe.cave_alloc_count = 0u;
    g_nprobe.site_count = 0u;
    *out_json = nprobe_build_state_json(0, err_buf);
    ReleaseSRWLockExclusive(&g_nprobe.lock);
    return -3;
}

ODT_EXPORT int32_t OdtNProbe_Stop(char **out_json) {
    if (out_json) *out_json = NULL;

    AcquireSRWLockExclusive(&g_nprobe.lock);
    if (InterlockedCompareExchange(&g_nprobe.active, 0, 0) == 0) {
        if (out_json) *out_json = nprobe_build_state_json(0, NULL);
        ReleaseSRWLockExclusive(&g_nprobe.lock);
        return 0;
    }

    // 1. Stop-the-world restore original bytes at all un-reverted probed sites.
    // Try one combined STW pass first; if multi-threaded contention blocks the batch and
    // multiple sites remain, fall back to reverting each remaining site individually so one
    // hot site cannot strand the rest.
    NProbePatchOp ops[NPROBE_MAX_SITES];
    uint32_t op_site_idx[NPROBE_MAX_SITES];
    uint32_t pending_count = 0u;
    for (uint32_t i = 0; i < g_nprobe.site_count; ++i) {
        if (g_nprobe.sites[i].reverted) continue;
        ops[pending_count].target = g_nprobe.sites[i].site_addr;
        ops[pending_count].bytes  = g_nprobe.sites[i].orig_bytes;
        ops[pending_count].len    = g_nprobe.sites[i].stolen_len;
        op_site_idx[pending_count] = i;
        pending_count++;
    }

    uint32_t remaining_unreverted = 0u;
    if (pending_count > 0u) {
        if (nprobe_stw_execute(ops, pending_count, NULL, 0u)) {
            for (uint32_t k = 0; k < pending_count; ++k) {
                g_nprobe.sites[op_site_idx[k]].reverted = 1u;
            }
        } else if (pending_count > 1u) {
            for (uint32_t k = 0; k < pending_count; ++k) {
                if (nprobe_stw_execute(&ops[k], 1u, NULL, 0u)) {
                    g_nprobe.sites[op_site_idx[k]].reverted = 1u;
                } else {
                    remaining_unreverted++;
                }
            }
        } else {
            remaining_unreverted = pending_count;
        }
    }

    g_nprobe.stop_qpc = qpc_now();
    if (remaining_unreverted > 0u) {
        // Keep active = 2 (revert pending) so OdtNProbe_Start cannot zero g_nprobe.sites
        // under live trampoline caves, and a subsequent OdtNProbe_Stop call retries only
        // the remaining un-reverted site(s).
        InterlockedExchange(&g_nprobe.active, 2);
        if (out_json) {
            char msg[192];
            snprintf(msg, sizeof(msg),
                "Warning: failed to revert %u of %u probe site(s); caves kept live and retry stop required",
                remaining_unreverted, g_nprobe.site_count);
            *out_json = nprobe_build_state_json(1, msg);
        }
        ReleaseSRWLockExclusive(&g_nprobe.lock);
        return -1;
    }

    // 2. Drain in_flight == 0 across all sites.
    int all_idle = 0;
    for (int w = 0; w < 250; ++w) {
        int busy = 0;
        for (uint32_t i = 0; i < g_nprobe.site_count; ++i) {
            if (InterlockedCompareExchange64(&g_nprobe.sites[i].in_flight, 0, 0) != 0) {
                busy = 1;
                break;
            }
        }
        if (!busy) { all_idle = 1; break; }
        Sleep(1);
    }

    // 3. Verify zero thread RIPs inside any cave page via stop-the-world check before VirtualFree.
    int caves_clear = 0;
    if (all_idle && g_nprobe.cave_alloc_count > 0u) {
        NProbeAddrRange watch[NPROBE_MAX_SITES];
        for (uint32_t a = 0; a < g_nprobe.cave_alloc_count; ++a) {
            watch[a].start = (uintptr_t)g_nprobe.cave_allocs[a];
            watch[a].end   = watch[a].start + g_nprobe.cave_alloc_sizes[a];
        }
        caves_clear = nprobe_stw_execute(NULL, 0u, watch, g_nprobe.cave_alloc_count);
    }

    if (g_nprobe.cave_alloc_count > 0u) {
        if (!all_idle || !caves_clear) {
            // Keep active = 2 and cave_allocs[] tracked so a subsequent OdtNProbe_Start cannot
            // memset g_nprobe.sites[] under still-running trampolines (which would underflow
            // in_flight to -1). Retry OdtNProbe_Stop will skip patching (reverted == 1u), drain
            // in_flight, re-verify RIPs, and free caves cleanly.
            InterlockedExchange(&g_nprobe.active, 2);
            if (out_json) {
                *out_json = nprobe_build_state_json(
                    1,
                    "Warning: probe sites reverted, but threads are still draining from cave pages; retry stop required");
            }
            ReleaseSRWLockExclusive(&g_nprobe.lock);
            return -1;
        }
        for (uint32_t a = 0; a < g_nprobe.cave_alloc_count; ++a) {
            if (g_nprobe.cave_allocs[a]) VirtualFree(g_nprobe.cave_allocs[a], 0, MEM_RELEASE);
            g_nprobe.cave_allocs[a] = NULL;
            g_nprobe.cave_alloc_sizes[a] = 0u;
        }
        g_nprobe.cave_alloc_count = 0u;
    }

    InterlockedExchange(&g_nprobe.active, 0);
    if (out_json) {
        *out_json = nprobe_build_state_json(0, NULL);
    }
    ReleaseSRWLockExclusive(&g_nprobe.lock);
    return 0;
}

ODT_EXPORT int32_t OdtNProbe_GetStatusJson(char **out_json) {
    if (!out_json) return -1;
    *out_json = NULL;
    AcquireSRWLockShared(&g_nprobe.lock);
    LONG act = InterlockedCompareExchange(&g_nprobe.active, 0, 0);
    *out_json = nprobe_build_state_json(act != 0 ? 1 : 0, act == 2 ? "Revert pending; retry OdtNProbe_Stop" : NULL);
    ReleaseSRWLockShared(&g_nprobe.lock);
    return 0;
}
