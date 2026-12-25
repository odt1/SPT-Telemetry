// -----------------------------------------------------------------------------
// ODT-Telemetry v2: Per-Stage CPU + RenderThread + GPU & ComputeBuffer Profiler
// Included from OdtHangWatch.c (compiled UCRT64, zero msvcrt.dll, zero idle cost).
//
// Strictly time-boxed:
// - When idle (probe inactive): ZERO D3D11 queries, ZERO vtable hooks, ZERO callbacks.
// - When active (OdtGpu_StartProbe .. OdtGpu_StopProbe):
//   * Acquires ID3D11Device + ImmediateContext once from a Unity Texture2D native ptr.
//   * Uses a 4-frame non-stalling D3D11_QUERY_TIMESTAMP + TIMESTAMP_DISJOINT ring.
//   * Unity CommandBuffers call CommandBuffer.IssuePluginEvent(OdtGpu_GetRenderEventCallback(), id)
//     to bracket frame begin/end and up to 160 named camera/CommandBuffer stages on the Render Thread.
//   * Records both GPU hardware timestamps AND Render-Thread QPC duration per pass.
//   * Optionally wraps ID3D11DeviceContext vtable entries ONLY for the probe window to count
//     Dispatch/DispatchIndirect (with threadgroup dims), Draw*, Map/UpdateSubresource/Copy*
//     buffer bytes & CPU stall time, and UAV-to-SRV/RTV hazards per pass, restoring the
//     exact original vtable pointers immediately on OdtGpu_StopProbe().
// -----------------------------------------------------------------------------

#include <d3d11.h>

#define GPU_RING_FRAMES       4
#define GPU_MAX_PASSES        160
#define GPU_MAX_SAMPLES       512
#define GPU_MAX_TRACKED_UAVS  16

#define GPU_EVT_FRAME_BEGIN   0x00010000
#define GPU_EVT_FRAME_END     0x00020000
#define GPU_EVT_PASS_BEGIN    0x00030000
#define GPU_EVT_PASS_END      0x00040000
#define GPU_EVT_MASK          0x00FF0000
#define GPU_EVT_PASS_MASK     0x0000FFFF
#define GPU_EVT_GEN_SHIFT     24
#define GPU_EVT_GEN_MASK      0x0F000000

typedef struct GpuPassCounters {
    uint32_t dispatches;
    uint32_t draws;
    uint64_t upload_bytes;
    uint64_t readback_bytes;
    uint64_t buffer_cpu_qpc;
    uint32_t uav_hazards;
    uint32_t last_dx, last_dy, last_dz;
    uint8_t  has_dispatch_dims;
    uint8_t  seen;
} GpuPassCounters;

typedef struct GpuFrameSlot {
    int in_flight;
    int pass_count;
    ID3D11Query *disjoint_q;
    ID3D11Query *frame_start_q;
    ID3D11Query *frame_end_q;
    ID3D11Query *pass_start_q[GPU_MAX_PASSES];
    ID3D11Query *pass_end_q[GPU_MAX_PASSES];
    uint64_t rt_start_qpc[GPU_MAX_PASSES];
    uint64_t rt_end_qpc[GPU_MAX_PASSES];
    GpuPassCounters counters[GPU_MAX_PASSES];
} GpuFrameSlot;

typedef struct GpuPassSummaryAccum {
    double   gpu_ms[GPU_MAX_SAMPLES];
    double   rt_cpu_ms[GPU_MAX_SAMPLES];
    int      gpu_sample_count;
    int      sample_count;
    uint64_t total_samples;
    uint64_t total_dispatches;
    uint64_t total_draws;
    uint64_t total_upload_bytes;
    uint64_t total_readback_bytes;
    double   total_buffer_cpu_ms;
    uint64_t total_uav_hazards;
    uint32_t last_dx, last_dy, last_dz;
    uint8_t  has_dispatch_dims;
} GpuPassSummaryAccum;

typedef struct GpuProbeState {
    SRWLOCK lock;
    ID3D11Device *device;
    ID3D11DeviceContext *ctx;
    volatile LONG active;
    volatile LONG hook_installed;
    volatile LONG in_render_cb;
    volatile LONG in_hook_cb;
    volatile LONG probe_gen;
    volatile LONG ring_open;        // 0 = closed/uninitialized (.bss), 1 = open
    int pass_count;
    volatile LONG active_slot_plus1; // 0 = no active slot (.bss), slot+1 = active ring slot
    int active_pass;
    uint32_t frame_seq;

    GpuFrameSlot ring[GPU_RING_FRAMES];

    // Accumulated resolved samples
    int frames_sampled;
    int disjoint_drops;
    double total_gpu_ms[GPU_MAX_SAMPLES];
    int total_gpu_count;
    GpuPassSummaryAccum pass_acc[GPU_MAX_PASSES];

    // Recently bound UAV resources (for UAV -> SRV/RTV hazard detection inside a frame)
    ID3D11Resource *recent_uavs[GPU_MAX_TRACKED_UAVS];
    int recent_uav_count;

    // Saved original ID3D11DeviceContext vtable function pointers
    ID3D11DeviceContextVtbl *patched_vtbl;
    void (STDMETHODCALLTYPE *orig_Draw)(ID3D11DeviceContext *, UINT, UINT);
    void (STDMETHODCALLTYPE *orig_DrawIndexed)(ID3D11DeviceContext *, UINT, UINT, INT);
    void (STDMETHODCALLTYPE *orig_DrawInstanced)(ID3D11DeviceContext *, UINT, UINT, UINT, UINT);
    void (STDMETHODCALLTYPE *orig_DrawIndexedInstanced)(ID3D11DeviceContext *, UINT, UINT, UINT, INT, UINT);
    void (STDMETHODCALLTYPE *orig_DrawInstancedIndirect)(ID3D11DeviceContext *, ID3D11Buffer *, UINT);
    void (STDMETHODCALLTYPE *orig_DrawIndexedInstancedIndirect)(ID3D11DeviceContext *, ID3D11Buffer *, UINT);
    void (STDMETHODCALLTYPE *orig_Dispatch)(ID3D11DeviceContext *, UINT, UINT, UINT);
    void (STDMETHODCALLTYPE *orig_DispatchIndirect)(ID3D11DeviceContext *, ID3D11Buffer *, UINT);
    HRESULT (STDMETHODCALLTYPE *orig_Map)(ID3D11DeviceContext *, ID3D11Resource *, UINT, D3D11_MAP, UINT, D3D11_MAPPED_SUBRESOURCE *);
    void (STDMETHODCALLTYPE *orig_UpdateSubresource)(ID3D11DeviceContext *, ID3D11Resource *, UINT, const D3D11_BOX *, const void *, UINT, UINT);
    void (STDMETHODCALLTYPE *orig_CopyResource)(ID3D11DeviceContext *, ID3D11Resource *, ID3D11Resource *);
    void (STDMETHODCALLTYPE *orig_CopySubresourceRegion)(ID3D11DeviceContext *, ID3D11Resource *, UINT, UINT, UINT, UINT, ID3D11Resource *, UINT, const D3D11_BOX *);
    void (STDMETHODCALLTYPE *orig_CSSetUnorderedAccessViews)(ID3D11DeviceContext *, UINT, UINT, ID3D11UnorderedAccessView *const *, const UINT *);
    void (STDMETHODCALLTYPE *orig_CSSetShaderResources)(ID3D11DeviceContext *, UINT, UINT, ID3D11ShaderResourceView *const *);
    void (STDMETHODCALLTYPE *orig_PSSetShaderResources)(ID3D11DeviceContext *, UINT, UINT, ID3D11ShaderResourceView *const *);
} GpuProbeState;

static GpuProbeState g_gpu = { .lock = SRWLOCK_INIT };

static uint64_t gpu_query_buffer_desc(ID3D11Resource *res, D3D11_USAGE *out_usage) {
    if (out_usage) *out_usage = D3D11_USAGE_DEFAULT;
    if (!res) return 0u;
    D3D11_RESOURCE_DIMENSION dim = D3D11_RESOURCE_DIMENSION_UNKNOWN;
    res->lpVtbl->GetType(res, &dim);
    if (dim == D3D11_RESOURCE_DIMENSION_BUFFER) {
        ID3D11Buffer *buf = (ID3D11Buffer *)res;
        D3D11_BUFFER_DESC desc;
        memset(&desc, 0, sizeof(desc));
        buf->lpVtbl->GetDesc(buf, &desc);
        if (out_usage) *out_usage = desc.Usage;
        return (uint64_t)desc.ByteWidth;
    }
    return 0u;
}

static uint64_t gpu_query_buffer_bytes(ID3D11Resource *res) {
    return gpu_query_buffer_desc(res, NULL);
}

static GpuPassCounters *gpu_current_counters(void) {
    if (!InterlockedCompareExchange(&g_gpu.active, 0, 0)) return NULL;
    if (InterlockedCompareExchange(&g_gpu.ring_open, 0, 0) == 0) return NULL;
    int slot = (int)InterlockedCompareExchange(&g_gpu.active_slot_plus1, 0, 0) - 1;
    int pass = g_gpu.active_pass;
    if (slot < 0 || slot >= GPU_RING_FRAMES) return NULL;
    if (pass < 0 || pass >= g_gpu.pass_count || pass >= GPU_MAX_PASSES) return NULL;
    return &g_gpu.ring[slot].counters[pass];
}

static void gpu_track_uav_res(ID3D11Resource *res) {
    if (!res) return;
    for (int i = 0; i < g_gpu.recent_uav_count; ++i) {
        if (g_gpu.recent_uavs[i] == res) return;
    }
    if (g_gpu.recent_uav_count < GPU_MAX_TRACKED_UAVS) {
        g_gpu.recent_uavs[g_gpu.recent_uav_count++] = res;
    }
}

static int gpu_was_recent_uav(ID3D11Resource *res) {
    if (!res) return 0;
    for (int i = 0; i < g_gpu.recent_uav_count; ++i) {
        if (g_gpu.recent_uavs[i] == res) return 1;
    }
    return 0;
}

// --- Time-boxed D3D11 ImmediateContext wrappers ---

static void STDMETHODCALLTYPE hook_Draw(ID3D11DeviceContext *This, UINT vc, UINT sv) {
    InterlockedIncrement(&g_gpu.in_hook_cb);
    if (This == g_gpu.ctx) {
        GpuPassCounters *c = gpu_current_counters();
        if (c) c->draws++;
    }
    g_gpu.orig_Draw(This, vc, sv);
    InterlockedDecrement(&g_gpu.in_hook_cb);
}

static void STDMETHODCALLTYPE hook_DrawIndexed(ID3D11DeviceContext *This, UINT ic, UINT si, INT bv) {
    InterlockedIncrement(&g_gpu.in_hook_cb);
    if (This == g_gpu.ctx) {
        GpuPassCounters *c = gpu_current_counters();
        if (c) c->draws++;
    }
    g_gpu.orig_DrawIndexed(This, ic, si, bv);
    InterlockedDecrement(&g_gpu.in_hook_cb);
}

static void STDMETHODCALLTYPE hook_DrawInstanced(ID3D11DeviceContext *This, UINT vpc, UINT ic, UINT sv, UINT si) {
    InterlockedIncrement(&g_gpu.in_hook_cb);
    if (This == g_gpu.ctx) {
        GpuPassCounters *c = gpu_current_counters();
        if (c) c->draws++;
    }
    g_gpu.orig_DrawInstanced(This, vpc, ic, sv, si);
    InterlockedDecrement(&g_gpu.in_hook_cb);
}

static void STDMETHODCALLTYPE hook_DrawIndexedInstanced(ID3D11DeviceContext *This, UINT ipc, UINT ic, UINT si, INT bv, UINT sil) {
    InterlockedIncrement(&g_gpu.in_hook_cb);
    if (This == g_gpu.ctx) {
        GpuPassCounters *c = gpu_current_counters();
        if (c) c->draws++;
    }
    g_gpu.orig_DrawIndexedInstanced(This, ipc, ic, si, bv, sil);
    InterlockedDecrement(&g_gpu.in_hook_cb);
}

static void STDMETHODCALLTYPE hook_DrawInstancedIndirect(ID3D11DeviceContext *This, ID3D11Buffer *buf, UINT off) {
    InterlockedIncrement(&g_gpu.in_hook_cb);
    if (This == g_gpu.ctx) {
        GpuPassCounters *c = gpu_current_counters();
        if (c) c->draws++;
    }
    g_gpu.orig_DrawInstancedIndirect(This, buf, off);
    InterlockedDecrement(&g_gpu.in_hook_cb);
}

static void STDMETHODCALLTYPE hook_DrawIndexedInstancedIndirect(ID3D11DeviceContext *This, ID3D11Buffer *buf, UINT off) {
    InterlockedIncrement(&g_gpu.in_hook_cb);
    if (This == g_gpu.ctx) {
        GpuPassCounters *c = gpu_current_counters();
        if (c) c->draws++;
    }
    g_gpu.orig_DrawIndexedInstancedIndirect(This, buf, off);
    InterlockedDecrement(&g_gpu.in_hook_cb);
}

static void STDMETHODCALLTYPE hook_Dispatch(ID3D11DeviceContext *This, UINT x, UINT y, UINT z) {
    InterlockedIncrement(&g_gpu.in_hook_cb);
    if (This == g_gpu.ctx) {
        GpuPassCounters *c = gpu_current_counters();
        if (c) {
            c->dispatches++;
            c->last_dx = x;
            c->last_dy = y;
            c->last_dz = z;
            c->has_dispatch_dims = 1;
        }
    }
    g_gpu.orig_Dispatch(This, x, y, z);
    InterlockedDecrement(&g_gpu.in_hook_cb);
}

static void STDMETHODCALLTYPE hook_DispatchIndirect(ID3D11DeviceContext *This, ID3D11Buffer *buf, UINT off) {
    InterlockedIncrement(&g_gpu.in_hook_cb);
    if (This == g_gpu.ctx) {
        GpuPassCounters *c = gpu_current_counters();
        if (c) c->dispatches++;
    }
    g_gpu.orig_DispatchIndirect(This, buf, off);
    InterlockedDecrement(&g_gpu.in_hook_cb);
}

static HRESULT STDMETHODCALLTYPE hook_Map(
    ID3D11DeviceContext *This,
    ID3D11Resource *pResource,
    UINT Subresource,
    D3D11_MAP MapType,
    UINT MapFlags,
    D3D11_MAPPED_SUBRESOURCE *pMappedResource)
{
    InterlockedIncrement(&g_gpu.in_hook_cb);
    HRESULT hr;
    if (This == g_gpu.ctx) {
        GpuPassCounters *c = gpu_current_counters();
        if (c) {
            uint64_t t0 = (uint64_t)qpc_now();
            hr = g_gpu.orig_Map(This, pResource, Subresource, MapType, MapFlags, pMappedResource);
            uint64_t dt = (uint64_t)qpc_now() - t0;
            if (SUCCEEDED(hr)) {
                uint64_t b = gpu_query_buffer_bytes(pResource);
                if (b > 0u) {
                    c->buffer_cpu_qpc += dt;
                    if (MapType == D3D11_MAP_READ || MapType == D3D11_MAP_READ_WRITE)
                        c->readback_bytes += b;
                    else
                        c->upload_bytes += b;
                }
            }
            InterlockedDecrement(&g_gpu.in_hook_cb);
            return hr;
        }
    }
    hr = g_gpu.orig_Map(This, pResource, Subresource, MapType, MapFlags, pMappedResource);
    InterlockedDecrement(&g_gpu.in_hook_cb);
    return hr;
}

static void STDMETHODCALLTYPE hook_UpdateSubresource(
    ID3D11DeviceContext *This,
    ID3D11Resource *pDst,
    UINT dstSub,
    const D3D11_BOX *pBox,
    const void *pSrcData,
    UINT srcRowPitch,
    UINT srcDepthPitch)
{
    InterlockedIncrement(&g_gpu.in_hook_cb);
    if (This == g_gpu.ctx) {
        GpuPassCounters *c = gpu_current_counters();
        if (c) {
            uint64_t b = gpu_query_buffer_bytes(pDst);
            if (b > 0u) {
                uint64_t t0 = (uint64_t)qpc_now();
                g_gpu.orig_UpdateSubresource(This, pDst, dstSub, pBox, pSrcData, srcRowPitch, srcDepthPitch);
                c->buffer_cpu_qpc += ((uint64_t)qpc_now() - t0);
                if (pBox && pBox->right > pBox->left)
                    c->upload_bytes += (uint64_t)(pBox->right - pBox->left);
                else
                    c->upload_bytes += b;
                InterlockedDecrement(&g_gpu.in_hook_cb);
                return;
            }
        }
    }
    g_gpu.orig_UpdateSubresource(This, pDst, dstSub, pBox, pSrcData, srcRowPitch, srcDepthPitch);
    InterlockedDecrement(&g_gpu.in_hook_cb);
}

static void STDMETHODCALLTYPE hook_CopyResource(ID3D11DeviceContext *This, ID3D11Resource *pDst, ID3D11Resource *pSrc) {
    InterlockedIncrement(&g_gpu.in_hook_cb);
    if (This == g_gpu.ctx) {
        GpuPassCounters *c = gpu_current_counters();
        if (c) {
            D3D11_USAGE srcUsage = D3D11_USAGE_DEFAULT;
            D3D11_USAGE dstUsage = D3D11_USAGE_DEFAULT;
            uint64_t b = gpu_query_buffer_desc(pSrc, &srcUsage);
            if (b > 0u) {
                (void)gpu_query_buffer_desc(pDst, &dstUsage);
                if (dstUsage == D3D11_USAGE_STAGING) c->readback_bytes += b;
                else if (srcUsage == D3D11_USAGE_STAGING) c->upload_bytes += b;
            }
        }
    }
    g_gpu.orig_CopyResource(This, pDst, pSrc);
    InterlockedDecrement(&g_gpu.in_hook_cb);
}

static void STDMETHODCALLTYPE hook_CopySubresourceRegion(
    ID3D11DeviceContext *This,
    ID3D11Resource *pDst, UINT dstSub, UINT dstX, UINT dstY, UINT dstZ,
    ID3D11Resource *pSrc, UINT srcSub, const D3D11_BOX *pSrcBox)
{
    InterlockedIncrement(&g_gpu.in_hook_cb);
    if (This == g_gpu.ctx) {
        GpuPassCounters *c = gpu_current_counters();
        if (c) {
            D3D11_USAGE srcUsage = D3D11_USAGE_DEFAULT;
            D3D11_USAGE dstUsage = D3D11_USAGE_DEFAULT;
            uint64_t b = gpu_query_buffer_desc(pSrc, &srcUsage);
            if (b > 0u) {
                (void)gpu_query_buffer_desc(pDst, &dstUsage);
                uint64_t xfer = (pSrcBox && pSrcBox->right > pSrcBox->left) ? (uint64_t)(pSrcBox->right - pSrcBox->left) : b;
                if (dstUsage == D3D11_USAGE_STAGING) c->readback_bytes += xfer;
                else if (srcUsage == D3D11_USAGE_STAGING) c->upload_bytes += xfer;
            }
        }
    }
    g_gpu.orig_CopySubresourceRegion(This, pDst, dstSub, dstX, dstY, dstZ, pSrc, srcSub, pSrcBox);
    InterlockedDecrement(&g_gpu.in_hook_cb);
}

static void STDMETHODCALLTYPE hook_CSSetUnorderedAccessViews(
    ID3D11DeviceContext *This,
    UINT startSlot, UINT numUAVs,
    ID3D11UnorderedAccessView *const *ppUAVs,
    const UINT *pInitialCounts)
{
    InterlockedIncrement(&g_gpu.in_hook_cb);
    if (This == g_gpu.ctx && ppUAVs && InterlockedCompareExchange(&g_gpu.active, 0, 0)) {
        for (UINT i = 0; i < numUAVs && i < 8u; ++i) {
            if (ppUAVs[i]) {
                ID3D11Resource *res = NULL;
                ppUAVs[i]->lpVtbl->GetResource(ppUAVs[i], &res);
                if (res) {
                    gpu_track_uav_res(res);
                    res->lpVtbl->Release(res);
                }
            }
        }
    }
    g_gpu.orig_CSSetUnorderedAccessViews(This, startSlot, numUAVs, ppUAVs, pInitialCounts);
    InterlockedDecrement(&g_gpu.in_hook_cb);
}

static void gpu_check_srv_uav_hazards(UINT numViews, ID3D11ShaderResourceView *const *ppSRVs) {
    if (!ppSRVs || g_gpu.recent_uav_count == 0) return;
    GpuPassCounters *c = gpu_current_counters();
    if (!c) return;
    for (UINT i = 0; i < numViews && i < 16u; ++i) {
        if (!ppSRVs[i]) continue;
        ID3D11Resource *res = NULL;
        ppSRVs[i]->lpVtbl->GetResource(ppSRVs[i], &res);
        if (res) {
            if (gpu_was_recent_uav(res)) c->uav_hazards++;
            res->lpVtbl->Release(res);
        }
    }
}

static void STDMETHODCALLTYPE hook_CSSetShaderResources(
    ID3D11DeviceContext *This, UINT startSlot, UINT numViews, ID3D11ShaderResourceView *const *ppSRVs)
{
    InterlockedIncrement(&g_gpu.in_hook_cb);
    if (This == g_gpu.ctx && InterlockedCompareExchange(&g_gpu.active, 0, 0)) {
        gpu_check_srv_uav_hazards(numViews, ppSRVs);
    }
    g_gpu.orig_CSSetShaderResources(This, startSlot, numViews, ppSRVs);
    InterlockedDecrement(&g_gpu.in_hook_cb);
}

static void STDMETHODCALLTYPE hook_PSSetShaderResources(
    ID3D11DeviceContext *This, UINT startSlot, UINT numViews, ID3D11ShaderResourceView *const *ppSRVs)
{
    InterlockedIncrement(&g_gpu.in_hook_cb);
    if (This == g_gpu.ctx && InterlockedCompareExchange(&g_gpu.active, 0, 0)) {
        gpu_check_srv_uav_hazards(numViews, ppSRVs);
    }
    g_gpu.orig_PSSetShaderResources(This, startSlot, numViews, ppSRVs);
    InterlockedDecrement(&g_gpu.in_hook_cb);
}

static void gpu_install_vtable_hooks_locked(void) {
    if (g_gpu.hook_installed || !g_gpu.ctx || !g_gpu.ctx->lpVtbl) return;
    ID3D11DeviceContextVtbl *v = g_gpu.ctx->lpVtbl;
    if (v->Draw == hook_Draw) {
        g_gpu.patched_vtbl = v;
        InterlockedExchange(&g_gpu.hook_installed, 1);
        return;
    }
    DWORD oldProt = 0;
    if (!VirtualProtect(v, sizeof(ID3D11DeviceContextVtbl), PAGE_READWRITE, &oldProt)) return;

    g_gpu.patched_vtbl = v;
    g_gpu.orig_Draw = v->Draw;
    g_gpu.orig_DrawIndexed = v->DrawIndexed;
    g_gpu.orig_DrawInstanced = v->DrawInstanced;
    g_gpu.orig_DrawIndexedInstanced = v->DrawIndexedInstanced;
    g_gpu.orig_DrawInstancedIndirect = v->DrawInstancedIndirect;
    g_gpu.orig_DrawIndexedInstancedIndirect = v->DrawIndexedInstancedIndirect;
    g_gpu.orig_Dispatch = v->Dispatch;
    g_gpu.orig_DispatchIndirect = v->DispatchIndirect;
    g_gpu.orig_Map = v->Map;
    g_gpu.orig_UpdateSubresource = v->UpdateSubresource;
    g_gpu.orig_CopyResource = v->CopyResource;
    g_gpu.orig_CopySubresourceRegion = v->CopySubresourceRegion;
    g_gpu.orig_CSSetUnorderedAccessViews = v->CSSetUnorderedAccessViews;
    g_gpu.orig_CSSetShaderResources = v->CSSetShaderResources;
    g_gpu.orig_PSSetShaderResources = v->PSSetShaderResources;

    InterlockedExchangePointer((PVOID volatile *)&v->Draw, (PVOID)hook_Draw);
    InterlockedExchangePointer((PVOID volatile *)&v->DrawIndexed, (PVOID)hook_DrawIndexed);
    InterlockedExchangePointer((PVOID volatile *)&v->DrawInstanced, (PVOID)hook_DrawInstanced);
    InterlockedExchangePointer((PVOID volatile *)&v->DrawIndexedInstanced, (PVOID)hook_DrawIndexedInstanced);
    InterlockedExchangePointer((PVOID volatile *)&v->DrawInstancedIndirect, (PVOID)hook_DrawInstancedIndirect);
    InterlockedExchangePointer((PVOID volatile *)&v->DrawIndexedInstancedIndirect, (PVOID)hook_DrawIndexedInstancedIndirect);
    InterlockedExchangePointer((PVOID volatile *)&v->Dispatch, (PVOID)hook_Dispatch);
    InterlockedExchangePointer((PVOID volatile *)&v->DispatchIndirect, (PVOID)hook_DispatchIndirect);
    InterlockedExchangePointer((PVOID volatile *)&v->Map, (PVOID)hook_Map);
    InterlockedExchangePointer((PVOID volatile *)&v->UpdateSubresource, (PVOID)hook_UpdateSubresource);
    InterlockedExchangePointer((PVOID volatile *)&v->CopyResource, (PVOID)hook_CopyResource);
    InterlockedExchangePointer((PVOID volatile *)&v->CopySubresourceRegion, (PVOID)hook_CopySubresourceRegion);
    InterlockedExchangePointer((PVOID volatile *)&v->CSSetUnorderedAccessViews, (PVOID)hook_CSSetUnorderedAccessViews);
    InterlockedExchangePointer((PVOID volatile *)&v->CSSetShaderResources, (PVOID)hook_CSSetShaderResources);
    InterlockedExchangePointer((PVOID volatile *)&v->PSSetShaderResources, (PVOID)hook_PSSetShaderResources);

    DWORD tmpProt = 0;
    VirtualProtect(v, sizeof(ID3D11DeviceContextVtbl), oldProt, &tmpProt);
    InterlockedExchange(&g_gpu.hook_installed, 1);
}

static void gpu_uninstall_vtable_hooks_locked(void) {
    if (!g_gpu.hook_installed || !g_gpu.patched_vtbl) return;
    ID3D11DeviceContextVtbl *v = g_gpu.patched_vtbl;
    DWORD oldProt = 0;
    if (!VirtualProtect(v, sizeof(ID3D11DeviceContextVtbl), PAGE_READWRITE, &oldProt)) {
        // Keep hook_installed=1 so a subsequent start never overwrites orig_* with hook_*.
        return;
    }
    InterlockedExchangePointer((PVOID volatile *)&v->Draw, (PVOID)g_gpu.orig_Draw);
    InterlockedExchangePointer((PVOID volatile *)&v->DrawIndexed, (PVOID)g_gpu.orig_DrawIndexed);
    InterlockedExchangePointer((PVOID volatile *)&v->DrawInstanced, (PVOID)g_gpu.orig_DrawInstanced);
    InterlockedExchangePointer((PVOID volatile *)&v->DrawIndexedInstanced, (PVOID)g_gpu.orig_DrawIndexedInstanced);
    InterlockedExchangePointer((PVOID volatile *)&v->DrawInstancedIndirect, (PVOID)g_gpu.orig_DrawInstancedIndirect);
    InterlockedExchangePointer((PVOID volatile *)&v->DrawIndexedInstancedIndirect, (PVOID)g_gpu.orig_DrawIndexedInstancedIndirect);
    InterlockedExchangePointer((PVOID volatile *)&v->Dispatch, (PVOID)g_gpu.orig_Dispatch);
    InterlockedExchangePointer((PVOID volatile *)&v->DispatchIndirect, (PVOID)g_gpu.orig_DispatchIndirect);
    InterlockedExchangePointer((PVOID volatile *)&v->Map, (PVOID)g_gpu.orig_Map);
    InterlockedExchangePointer((PVOID volatile *)&v->UpdateSubresource, (PVOID)g_gpu.orig_UpdateSubresource);
    InterlockedExchangePointer((PVOID volatile *)&v->CopyResource, (PVOID)g_gpu.orig_CopyResource);
    InterlockedExchangePointer((PVOID volatile *)&v->CopySubresourceRegion, (PVOID)g_gpu.orig_CopySubresourceRegion);
    InterlockedExchangePointer((PVOID volatile *)&v->CSSetUnorderedAccessViews, (PVOID)g_gpu.orig_CSSetUnorderedAccessViews);
    InterlockedExchangePointer((PVOID volatile *)&v->CSSetShaderResources, (PVOID)g_gpu.orig_CSSetShaderResources);
    InterlockedExchangePointer((PVOID volatile *)&v->PSSetShaderResources, (PVOID)g_gpu.orig_PSSetShaderResources);
    DWORD tmpProt = 0;
    VirtualProtect(v, sizeof(ID3D11DeviceContextVtbl), oldProt, &tmpProt);
    g_gpu.patched_vtbl = NULL;
    InterlockedExchange(&g_gpu.hook_installed, 0);
}

static int gpu_drain_callbacks_locked(DWORD timeout_ms) {
    ensure_qpc_freq();
    int64_t deadline = qpc_now() + ((int64_t)timeout_ms * g_qpc_freq) / 1000LL;
    for (;;) {
        if (InterlockedCompareExchange(&g_gpu.in_render_cb, 0, 0) == 0 &&
            InterlockedCompareExchange(&g_gpu.in_hook_cb, 0, 0) == 0) {
            return 1;
        }
        if (qpc_now() >= deadline) return 0;
        Sleep(1);
    }
}

static void gpu_release_ring_locked(void) {
    for (int f = 0; f < GPU_RING_FRAMES; ++f) {
        GpuFrameSlot *s = &g_gpu.ring[f];
        if (s->disjoint_q) { s->disjoint_q->lpVtbl->Release(s->disjoint_q); s->disjoint_q = NULL; }
        if (s->frame_start_q) { s->frame_start_q->lpVtbl->Release(s->frame_start_q); s->frame_start_q = NULL; }
        if (s->frame_end_q) { s->frame_end_q->lpVtbl->Release(s->frame_end_q); s->frame_end_q = NULL; }
        for (int p = 0; p < GPU_MAX_PASSES; ++p) {
            if (s->pass_start_q[p]) { s->pass_start_q[p]->lpVtbl->Release(s->pass_start_q[p]); s->pass_start_q[p] = NULL; }
            if (s->pass_end_q[p]) { s->pass_end_q[p]->lpVtbl->Release(s->pass_end_q[p]); s->pass_end_q[p] = NULL; }
        }
        s->in_flight = 0;
    }
}

static void gpu_retire_slot(GpuFrameSlot *s) {
    if (!s || !s->in_flight || !g_gpu.ctx || !s->disjoint_q) return;

    D3D11_QUERY_DATA_TIMESTAMP_DISJOINT dj;
    memset(&dj, 0, sizeof(dj));
    HRESULT hr = g_gpu.ctx->lpVtbl->GetData(
        g_gpu.ctx, (ID3D11Asynchronous *)s->disjoint_q, &dj, sizeof(dj), D3D11_ASYNC_GETDATA_DONOTFLUSH);
    if (hr != S_OK) {
        // Not ready yet: never stall the render thread! Drop and reuse cleanly.
        s->in_flight = 0;
        return;
    }
    if (dj.Disjoint || dj.Frequency == 0u) {
        g_gpu.disjoint_drops++;
        s->in_flight = 0;
        return;
    }

    double freqMs = (double)dj.Frequency / 1000.0;
    double qpcFreqMs = (double)(g_qpc_freq > 0 ? g_qpc_freq : 10000000LL) / 1000.0;

    UINT64 tStart = 0, tEnd = 0;
    if (s->frame_start_q && s->frame_end_q &&
        g_gpu.ctx->lpVtbl->GetData(g_gpu.ctx, (ID3D11Asynchronous *)s->frame_start_q, &tStart, sizeof(tStart), D3D11_ASYNC_GETDATA_DONOTFLUSH) == S_OK &&
        g_gpu.ctx->lpVtbl->GetData(g_gpu.ctx, (ID3D11Asynchronous *)s->frame_end_q, &tEnd, sizeof(tEnd), D3D11_ASYNC_GETDATA_DONOTFLUSH) == S_OK &&
        tEnd >= tStart)
    {
        if (g_gpu.total_gpu_count < GPU_MAX_SAMPLES) {
            g_gpu.total_gpu_ms[g_gpu.total_gpu_count++] = (double)(tEnd - tStart) / freqMs;
        }
    }

    g_gpu.frames_sampled++;

    for (int p = 0; p < s->pass_count && p < GPU_MAX_PASSES; ++p) {
        GpuPassCounters *c = &s->counters[p];
        if (!c->seen) continue;
        GpuPassSummaryAccum *acc = &g_gpu.pass_acc[p];

        UINT64 ps = 0, pe = 0;
        double gpuMs = -1.0;
        if (s->pass_start_q[p] && s->pass_end_q[p] &&
            g_gpu.ctx->lpVtbl->GetData(g_gpu.ctx, (ID3D11Asynchronous *)s->pass_start_q[p], &ps, sizeof(ps), D3D11_ASYNC_GETDATA_DONOTFLUSH) == S_OK &&
            g_gpu.ctx->lpVtbl->GetData(g_gpu.ctx, (ID3D11Asynchronous *)s->pass_end_q[p], &pe, sizeof(pe), D3D11_ASYNC_GETDATA_DONOTFLUSH) == S_OK &&
            pe >= ps)
        {
            gpuMs = (double)(pe - ps) / freqMs;
        }

        double rtMs = (s->rt_end_qpc[p] >= s->rt_start_qpc[p])
            ? (double)(s->rt_end_qpc[p] - s->rt_start_qpc[p]) / qpcFreqMs
            : 0.0;

        acc->total_samples++;
        if (acc->sample_count < GPU_MAX_SAMPLES) {
            acc->rt_cpu_ms[acc->sample_count++] = rtMs;
        }
        if (gpuMs >= 0.0 && acc->gpu_sample_count < GPU_MAX_SAMPLES) {
            acc->gpu_ms[acc->gpu_sample_count++] = gpuMs;
        }
        acc->total_dispatches += c->dispatches;
        acc->total_draws += c->draws;
        acc->total_upload_bytes += c->upload_bytes;
        acc->total_readback_bytes += c->readback_bytes;
        acc->total_buffer_cpu_ms += (double)c->buffer_cpu_qpc / qpcFreqMs;
        acc->total_uav_hazards += c->uav_hazards;
        if (c->has_dispatch_dims) {
            acc->last_dx = c->last_dx;
            acc->last_dy = c->last_dy;
            acc->last_dz = c->last_dz;
            acc->has_dispatch_dims = 1;
        }
    }

    s->in_flight = 0;
}

static LONG gpu_advance_probe_gen_locked(void) {
    LONG next_gen = (InterlockedIncrement(&g_gpu.probe_gen) & 0x0F);
    if (next_gen == 0) {
        next_gen = (InterlockedIncrement(&g_gpu.probe_gen) & 0x0F);
    }
    return next_gen;
}

static int gpu_close_and_release_ring_locked(uint32_t frame_wait_ms, uint32_t drain_ms) {
    // Allow an in-flight mid-frame RenderThread GPU_EVT_FRAME_END to close the active
    // disjoint query cleanly while probe_gen is still valid and ring_open == 1.
    if (frame_wait_ms > 0u && InterlockedCompareExchange(&g_gpu.ring_open, 0, 0) != 0) {
        int64_t wait_deadline = qpc_now() + ((int64_t)frame_wait_ms * g_qpc_freq) / 1000LL;
        while (InterlockedCompareExchange(&g_gpu.active_slot_plus1, 0, 0) > 0) {
            if (qpc_now() >= wait_deadline) break;
            Sleep(1);
        }
    }

    // Fence off all future RenderThread callbacks BEFORE draining and releasing queries.
    InterlockedExchange(&g_gpu.ring_open, 0);
    (void)gpu_advance_probe_gen_locked();

    int drained = gpu_drain_callbacks_locked(drain_ms);
    if (drained) {
        g_gpu.active_pass = -1;
        InterlockedExchange(&g_gpu.active_slot_plus1, 0);
        gpu_release_ring_locked();
    }
    return drained;
}

static void gpu_begin_frame_slot_rt(void) {
    int slot = (int)(g_gpu.frame_seq % GPU_RING_FRAMES);
    GpuFrameSlot *s = &g_gpu.ring[slot];
    if (s->in_flight) gpu_retire_slot(s);
    memset(s->counters, 0, sizeof(s->counters));
    memset(s->rt_start_qpc, 0, sizeof(s->rt_start_qpc));
    memset(s->rt_end_qpc, 0, sizeof(s->rt_end_qpc));
    s->pass_count = g_gpu.pass_count;
    InterlockedExchange(&g_gpu.active_slot_plus1, (LONG)(slot + 1));
    g_gpu.active_pass = -1;
    g_gpu.recent_uav_count = 0;
    if (s->disjoint_q) g_gpu.ctx->lpVtbl->Begin(g_gpu.ctx, (ID3D11Asynchronous *)s->disjoint_q);
    if (s->frame_start_q) g_gpu.ctx->lpVtbl->End(g_gpu.ctx, (ID3D11Asynchronous *)s->frame_start_q);
}

static void gpu_end_frame_slot_rt(void) {
    int slot = (int)InterlockedCompareExchange(&g_gpu.active_slot_plus1, 0, 0) - 1;
    if (slot >= 0 && slot < GPU_RING_FRAMES) {
        GpuFrameSlot *s = &g_gpu.ring[slot];
        if (s->frame_end_q) g_gpu.ctx->lpVtbl->End(g_gpu.ctx, (ID3D11Asynchronous *)s->frame_end_q);
        if (s->disjoint_q) g_gpu.ctx->lpVtbl->End(g_gpu.ctx, (ID3D11Asynchronous *)s->disjoint_q);
        s->in_flight = 1;
        g_gpu.frame_seq++;
    }
    g_gpu.active_pass = -1;
    InterlockedExchange(&g_gpu.active_slot_plus1, 0);
}

static void __stdcall odt_gpu_render_event(int event_id) {
    InterlockedIncrement(&g_gpu.in_render_cb);
    if (InterlockedCompareExchange(&g_gpu.ring_open, 0, 0) == 0 || !g_gpu.ctx) {
        InterlockedDecrement(&g_gpu.in_render_cb);
        return;
    }

    int kind = event_id & GPU_EVT_MASK;
    int ev_gen = (event_id & GPU_EVT_GEN_MASK) >> GPU_EVT_GEN_SHIFT;
    int cur_gen = (int)(InterlockedCompareExchange(&g_gpu.probe_gen, 0, 0) & 0x0F);

    if (ev_gen != cur_gen) {
        InterlockedDecrement(&g_gpu.in_render_cb);
        return;
    }

    if (!InterlockedCompareExchange(&g_gpu.active, 0, 0)) {
        // If stopped mid-frame after FRAME_BEGIN, close the active disjoint query cleanly on RenderThread.
        if (kind == GPU_EVT_FRAME_END && InterlockedCompareExchange(&g_gpu.active_slot_plus1, 0, 0) > 0) {
            gpu_end_frame_slot_rt();
        }
        InterlockedDecrement(&g_gpu.in_render_cb);
        return;
    }

    int idx = event_id & GPU_EVT_PASS_MASK;

    if (kind == GPU_EVT_FRAME_BEGIN) {
        // Auto-close any open frame slot (e.g., if lastCam stopped rendering mid-probe).
        if (InterlockedCompareExchange(&g_gpu.active_slot_plus1, 0, 0) > 0) {
            gpu_end_frame_slot_rt();
        }
        gpu_begin_frame_slot_rt();
    } else if (kind == GPU_EVT_FRAME_END) {
        gpu_end_frame_slot_rt();
    } else if (kind == GPU_EVT_PASS_BEGIN) {
        if (InterlockedCompareExchange(&g_gpu.active_slot_plus1, 0, 0) <= 0) {
            // Fallback in case a camera pipeline skipped the FrameBegin CameraEvent.
            gpu_begin_frame_slot_rt();
        }
        int slot = (int)InterlockedCompareExchange(&g_gpu.active_slot_plus1, 0, 0) - 1;
        if (slot >= 0 && slot < GPU_RING_FRAMES && idx >= 0 && idx < g_gpu.pass_count && idx < GPU_MAX_PASSES) {
            GpuFrameSlot *s = &g_gpu.ring[slot];
            s->counters[idx].seen = 1;
            s->rt_start_qpc[idx] = (uint64_t)qpc_now();
            g_gpu.active_pass = idx;
            if (s->pass_start_q[idx]) g_gpu.ctx->lpVtbl->End(g_gpu.ctx, (ID3D11Asynchronous *)s->pass_start_q[idx]);
        }
    } else if (kind == GPU_EVT_PASS_END) {
        int slot = (int)InterlockedCompareExchange(&g_gpu.active_slot_plus1, 0, 0) - 1;
        if (slot >= 0 && slot < GPU_RING_FRAMES && idx >= 0 && idx < g_gpu.pass_count && idx < GPU_MAX_PASSES) {
            GpuFrameSlot *s = &g_gpu.ring[slot];
            if (s->pass_end_q[idx]) g_gpu.ctx->lpVtbl->End(g_gpu.ctx, (ID3D11Asynchronous *)s->pass_end_q[idx]);
            s->rt_end_qpc[idx] = (uint64_t)qpc_now();
            if (g_gpu.active_pass == idx) g_gpu.active_pass = -1;
        }
    }
    InterlockedDecrement(&g_gpu.in_render_cb);
}

ODT_EXPORT int __cdecl OdtGpu_InitFromTexture(void *native_texture_ptr) {
    if (!native_texture_ptr) return -1;
    AcquireSRWLockExclusive(&g_gpu.lock);
    if (g_gpu.device && g_gpu.ctx) {
        ReleaseSRWLockExclusive(&g_gpu.lock);
        return 0;
    }

    ID3D11DeviceChild *child = (ID3D11DeviceChild *)native_texture_ptr;
    ID3D11Device *dev = NULL;
    child->lpVtbl->GetDevice(child, &dev);
    if (!dev) {
        ReleaseSRWLockExclusive(&g_gpu.lock);
        return -2;
    }
    ID3D11DeviceContext *ctx = NULL;
    dev->lpVtbl->GetImmediateContext(dev, &ctx);
    if (!ctx) {
        dev->lpVtbl->Release(dev);
        ReleaseSRWLockExclusive(&g_gpu.lock);
        return -3;
    }

    g_gpu.device = dev;
    g_gpu.ctx = ctx;
    ReleaseSRWLockExclusive(&g_gpu.lock);
    return 0;
}

ODT_EXPORT void *__cdecl OdtGpu_GetRenderEventCallback(void) {
    return (void *)(uintptr_t)&odt_gpu_render_event;
}

ODT_EXPORT int __cdecl OdtGpu_GetProbeGeneration(void) {
    return (int)(InterlockedCompareExchange(&g_gpu.probe_gen, 0, 0) & 0x0F);
}

ODT_EXPORT uint32_t __cdecl OdtGpu_GetDeviceRemovedReason(void) {
    if (!g_gpu.device) return 0u;
    return (uint32_t)g_gpu.device->lpVtbl->GetDeviceRemovedReason(g_gpu.device);
}

ODT_EXPORT int __cdecl OdtGpu_StartProbe(int pass_count, int hook_d3d_context) {
    if (pass_count < 0) pass_count = 0;
    if (pass_count > GPU_MAX_PASSES) pass_count = GPU_MAX_PASSES;

    AcquireSRWLockExclusive(&g_gpu.lock);
    if (!g_gpu.device || !g_gpu.ctx) {
        ReleaseSRWLockExclusive(&g_gpu.lock);
        return -1;
    }

    InterlockedExchange(&g_gpu.active, 0);
    gpu_uninstall_vtable_hooks_locked();
    if (!gpu_close_and_release_ring_locked(0u, 250u)) {
        ReleaseSRWLockExclusive(&g_gpu.lock);
        return -4;
    }

    LONG next_gen = gpu_advance_probe_gen_locked();

    g_gpu.pass_count = pass_count;
    InterlockedExchange(&g_gpu.active_slot_plus1, 0);
    g_gpu.active_pass = -1;
    g_gpu.frame_seq = 0;
    g_gpu.frames_sampled = 0;
    g_gpu.disjoint_drops = 0;
    g_gpu.total_gpu_count = 0;
    g_gpu.recent_uav_count = 0;
    memset(g_gpu.pass_acc, 0, sizeof(g_gpu.pass_acc));

    D3D11_QUERY_DESC djDesc = { D3D11_QUERY_TIMESTAMP_DISJOINT, 0 };
    D3D11_QUERY_DESC tsDesc = { D3D11_QUERY_TIMESTAMP, 0 };

    for (int f = 0; f < GPU_RING_FRAMES; ++f) {
        GpuFrameSlot *s = &g_gpu.ring[f];
        if (FAILED(g_gpu.device->lpVtbl->CreateQuery(g_gpu.device, &djDesc, &s->disjoint_q)) ||
            FAILED(g_gpu.device->lpVtbl->CreateQuery(g_gpu.device, &tsDesc, &s->frame_start_q)) ||
            FAILED(g_gpu.device->lpVtbl->CreateQuery(g_gpu.device, &tsDesc, &s->frame_end_q)))
        {
            gpu_release_ring_locked();
            ReleaseSRWLockExclusive(&g_gpu.lock);
            return -2;
        }
        for (int p = 0; p < pass_count; ++p) {
            if (FAILED(g_gpu.device->lpVtbl->CreateQuery(g_gpu.device, &tsDesc, &s->pass_start_q[p])) ||
                FAILED(g_gpu.device->lpVtbl->CreateQuery(g_gpu.device, &tsDesc, &s->pass_end_q[p])))
            {
                gpu_release_ring_locked();
                ReleaseSRWLockExclusive(&g_gpu.lock);
                return -3;
            }
        }
    }

    if (hook_d3d_context) {
        gpu_install_vtable_hooks_locked();
    }

    InterlockedExchange(&g_gpu.ring_open, 1);
    InterlockedExchange(&g_gpu.active, 1);
    ReleaseSRWLockExclusive(&g_gpu.lock);
    return (int)next_gen;
}

ODT_EXPORT int __cdecl OdtGpu_StopProbe(void) {
    AcquireSRWLockExclusive(&g_gpu.lock);
    InterlockedExchange(&g_gpu.active, 0);
    gpu_uninstall_vtable_hooks_locked();
    int drained = gpu_close_and_release_ring_locked(50u, 250u);
    ReleaseSRWLockExclusive(&g_gpu.lock);
    return drained ? 0 : -1;
}

static int gpu_cmp_double(const void *a, const void *b) {
    double da = *(const double *)a;
    double db = *(const double *)b;
    return (da < db) ? -1 : ((da > db) ? 1 : 0);
}

static double gpu_percentile(const double *src, int n, double q) {
    if (!src || n <= 0) return 0.0;
    double tmp[GPU_MAX_SAMPLES];
    int m = n > GPU_MAX_SAMPLES ? GPU_MAX_SAMPLES : n;
    memcpy(tmp, src, (size_t)m * sizeof(double));
    qsort(tmp, (size_t)m, sizeof(double), gpu_cmp_double);
    double pos = q * (double)(m - 1);
    int lo = (int)pos;
    int hi = lo + 1 < m ? lo + 1 : m - 1;
    double frac = pos - (double)lo;
    return tmp[lo] + frac * (tmp[hi] - tmp[lo]);
}

ODT_EXPORT int __cdecl OdtGpu_PollResultsJson(char **out_json) {
    if (!out_json) return -1;
    *out_json = NULL;

    AcquireSRWLockExclusive(&g_gpu.lock);
    // Fence and drain RenderThread callbacks BEFORE reading accumulators when stopped so we never race RenderThread writes.
    int is_active = (InterlockedCompareExchange(&g_gpu.active, 0, 0) != 0);
    if (!is_active) {
        if (!gpu_close_and_release_ring_locked(0u, 250u)) {
            ReleaseSRWLockExclusive(&g_gpu.lock);
            return -3;
        }
    }
    // Do NOT call ID3D11DeviceContext::GetData from Unity's MainThread here (D3D11 ImmediateContext
    // is single-threaded to Unity's RenderThread; frames 0..N-4 were already retired on RenderThread).

    JsonWriter jw;
    jw_init_heap(&jw, 8192);
    double totalP50 = gpu_percentile(g_gpu.total_gpu_ms, g_gpu.total_gpu_count, 0.50);
    jw_printf(&jw, "{\"frames_sampled\":%d,\"disjoint_drops\":%d,\"total_gpu_p50_ms\":%.3f,\"passes\":[",
        g_gpu.frames_sampled, g_gpu.disjoint_drops, totalP50);

    for (int p = 0; p < g_gpu.pass_count && p < GPU_MAX_PASSES; ++p) {
        GpuPassSummaryAccum *acc = &g_gpu.pass_acc[p];
        if (p > 0) jw_puts(&jw, ",");
        int rtSc = acc->sample_count;
        int gpuSc = acc->gpu_sample_count;
        double gpuP50 = gpu_percentile(acc->gpu_ms, gpuSc, 0.50);
        double gpuP95 = gpu_percentile(acc->gpu_ms, gpuSc, 0.95);
        double rtP50 = gpu_percentile(acc->rt_cpu_ms, rtSc, 0.50);
        double denom = (acc->total_samples > 0u) ? (double)acc->total_samples : 1.0;

        jw_printf(&jw,
            "{\"pass_index\":%d,\"samples\":%llu,\"gpu_p50_ms\":%.3f,\"gpu_p95_ms\":%.3f,"
            "\"rt_cpu_p50_ms\":%.3f,\"dispatches\":%lld,\"draws\":%lld,"
            "\"buffer_upload_kb\":%.2f,\"buffer_readback_kb\":%.2f,\"buffer_cpu_ms\":%.3f,"
            "\"uav_hazards\":%lld",
            p, (unsigned long long)acc->total_samples, gpuP50, gpuP95, rtP50,
            (long long)((double)acc->total_dispatches / denom + 0.5),
            (long long)((double)acc->total_draws / denom + 0.5),
            ((double)acc->total_upload_bytes / denom) / 1024.0,
            ((double)acc->total_readback_bytes / denom) / 1024.0,
            acc->total_buffer_cpu_ms / denom,
            (long long)((double)acc->total_uav_hazards / denom + 0.5));
        if (acc->has_dispatch_dims) {
            char dims[48];
            snprintf(dims, sizeof(dims), "%ux%ux%u", acc->last_dx, acc->last_dy, acc->last_dz);
            jw_puts(&jw, ",\"dispatch_dims\":");
            jw_json_str(&jw, dims);
        }
        jw_puts(&jw, "}");
    }

    jw_puts(&jw, "]}");
    ReleaseSRWLockExclusive(&g_gpu.lock);

    if (jw.err || !jw.buf) {
        if (jw.buf) free(jw.buf);
        return -2;
    }
    *out_json = jw.buf;
    return 0;
}
