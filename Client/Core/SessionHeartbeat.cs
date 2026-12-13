using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using Comfort.Common;
using EFT;
using OdtTelemetry.Shared.Contracts;
using UnityEngine;
using UnityEngine.Profiling;

namespace OdtTelemetry.Core;

/// <summary>
/// 10-second low-frequency session-wide health strip (360 slots = 1 full hour of play, ~30 KB).
/// Sampled once every 20 ticks inside the existing 2 Hz cadence so per-frame cost is strictly zero.
/// Eliminates the "the problem started 10 minutes before F10" blind spot.
/// </summary>
internal sealed class SessionHeartbeatRing
{
    private const int Capacity = 360;
    private const double BytesPerMb = 1048576.0;

    [StructLayout(LayoutKind.Sequential)]
    private struct ProcessMemoryCountersEx
    {
        public uint cb;
        public uint PageFaultCount;
        public UIntPtr PeakWorkingSetSize;
        public UIntPtr WorkingSetSize;
        public UIntPtr QuotaPeakPagedPoolUsage;
        public UIntPtr QuotaPagedPoolUsage;
        public UIntPtr QuotaPeakNonPagedPoolUsage;
        public UIntPtr QuotaNonPagedPoolUsage;
        public UIntPtr PagefileUsage;
        public UIntPtr PeakPagefileUsage;
        public UIntPtr PrivateUsage;
    }

    [DllImport("kernel32.dll", ExactSpelling = true)]
    private static extern IntPtr GetCurrentProcess();

    [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool K32GetProcessMemoryInfo(IntPtr process, out ProcessMemoryCountersEx ppsmemCounters, uint cb);

    private readonly object _sync = new();
    private readonly SessionHeartbeatRow[] _ring = new SessionHeartbeatRow[Capacity];
    private int _writeIdx;
    private int _count;
    private int _ticksSinceLast = 19; // sample immediately on first 2 Hz tick

    internal void Tick2Hz(ref WorldScalars scalars, double fpsP50, double fpsP95, long realErrorsTotal)
    {
        if (++_ticksSinceLast < 20) return; // every 10 seconds
        _ticksSinceLast = 0;

        double privMb = 0.0;
        try
        {
            var pmc = new ProcessMemoryCountersEx { cb = (uint)Marshal.SizeOf<ProcessMemoryCountersEx>() };
            if (K32GetProcessMemoryInfo(GetCurrentProcess(), out pmc, pmc.cb))
                privMb = pmc.PrivateUsage.ToUInt64() / BytesPerMb;
        }
        catch { }

        double monoMb = 0.0;
        try { monoMb = Profiler.GetMonoUsedSizeLong() / BytesPerMb; } catch { }

        int bundles = 0;
        try
        {
            foreach (var _ in AssetBundle.GetAllLoadedAssetBundles()) bundles++;
        }
        catch { }

        int pools = 0;
        try
        {
            if (Singleton<ObjectsFactory>.Instantiated && Singleton<ObjectsFactory>.Instance?._pools != null)
            {
                foreach (var kv in Singleton<ObjectsFactory>.Instance._pools)
                {
                    if (kv.Value?.PoolsDictionary != null)
                        pools += kv.Value.PoolsDictionary.Count;
                }
            }
        }
        catch { }

        ulong mipUploads = 0;
        try { mipUploads = Texture.streamingMipmapUploadCount; } catch { }

        var row = new SessionHeartbeatRow
        {
            Utc = DateTime.UtcNow.ToString("O"),
            QpcTicks = QpcClock.Now(),
            UptimeS = Math.Round(Time.realtimeSinceStartup, 1),
            Map = string.IsNullOrWhiteSpace(scalars.MapId) ? "menu" : scalars.MapId,
            Phase = scalars.InRaid ? "raid" : (scalars.InHideout ? "hideout" : "menu"),
            FpsP50 = Math.Round(fpsP50, 1),
            FpsP95 = Math.Round(fpsP95, 1),
            RamPrivateMb = Math.Round(privMb, 1),
            MonoUsedMb = Math.Round(monoMb, 1),
            VramLocalMb = scalars.VramLocalMb >= 0 ? Math.Round(scalars.VramLocalMb, 1) : -1.0,
            VramNonlocalMb = scalars.VramNonlocalMb >= 0 ? Math.Round(scalars.VramNonlocalMb, 1) : -1.0,
            AssetBundles = bundles,
            ObjectsFactoryPools = pools,
            MipUploadsTotal = mipUploads,
            BotsAlive = scalars.BotsAlive,
            PhysicsBodies = scalars.PhysicsBodies,
            ErrorsRealTotal = realErrorsTotal
        };

        lock (_sync)
        {
            _ring[_writeIdx] = row;
            _writeIdx = (_writeIdx + 1) % Capacity;
            if (_count < Capacity) _count++;
        }
    }

    internal List<SessionHeartbeatRow> SnapshotChronological()
    {
        lock (_sync)
        {
            var list = new List<SessionHeartbeatRow>(_count);
            int start = _count < Capacity ? 0 : _writeIdx;
            for (int i = 0; i < _count; i++)
            {
                var r = _ring[(start + i) % Capacity];
                if (r != null) list.Add(r);
            }
            return list;
        }
    }

    internal static string FormatCsv(IReadOnlyList<SessionHeartbeatRow> rows)
    {
        var sb = new StringBuilder(Math.Max(256, (rows?.Count ?? 0) * 96));
        sb.AppendLine("utc,qpc_ticks,uptime_s,map,phase,fps_p50,fps_p95,ram_private_mb,mono_used_mb,vram_local_mb,vram_nonlocal_mb,asset_bundles,objects_factory_pools,mip_uploads_total,bots_alive,physics_bodies,errors_real_total");
        if (rows == null) return sb.ToString();
        var ic = CultureInfo.InvariantCulture;
        for (int i = 0; i < rows.Count; i++)
        {
            var r = rows[i];
            sb.Append(r.Utc).Append(',')
              .Append(r.QpcTicks).Append(',')
              .Append(r.UptimeS.ToString("F1", ic)).Append(',')
              .Append(r.Map).Append(',')
              .Append(r.Phase).Append(',')
              .Append(r.FpsP50.ToString("F1", ic)).Append(',')
              .Append(r.FpsP95.ToString("F1", ic)).Append(',')
              .Append(r.RamPrivateMb.ToString("F1", ic)).Append(',')
              .Append(r.MonoUsedMb.ToString("F1", ic)).Append(',')
              .Append(r.VramLocalMb.ToString("F1", ic)).Append(',')
              .Append(r.VramNonlocalMb.ToString("F1", ic)).Append(',')
              .Append(r.AssetBundles).Append(',')
              .Append(r.ObjectsFactoryPools).Append(',')
              .Append(r.MipUploadsTotal).Append(',')
              .Append(r.BotsAlive).Append(',')
              .Append(r.PhysicsBodies).Append(',')
              .Append(r.ErrorsRealTotal).Append('\n');
        }
        return sb.ToString();
    }
}
