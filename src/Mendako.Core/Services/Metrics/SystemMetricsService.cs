using System.Diagnostics;
using Mendako.DTOs;
using Mendako.Services.Ingress;

namespace Mendako.Services
{
    public sealed class SystemMetricsService(
        DnsListenService dnsListenService,
        ProxyEdgeHostedService edgeService,
        ILogger<SystemMetricsService> logger,
        RuntimeMetricsState? metricsState = null) : BackgroundService
    {
        private const int MaxSamples = 90;
        private static readonly TimeSpan SampleInterval = TimeSpan.FromSeconds(2);

        private readonly Lock _lock = new();
        private readonly Queue<MetricsSampleDto> _history = new(MaxSamples);

        private TimeSpan _prevCpuTime;
        private DateTime _prevTimestampUtc;
        private long _prevDnsTotal;
        private long _prevDnsBlocked;
        private ulong _prevIngressTx;
        private ulong _prevIngressRx;
        private bool _hasPrev;

        public MetricsOverviewDto GetOverview()
        {
            var enabled = metricsState?.IsEnabled ?? true;
            List<MetricsSampleDto> snapshot;
            lock (_lock)
            {
                if (enabled && _history.Count == 0)
                {
                    SampleOnceLocked();
                }
                snapshot = [.. _history];
            }

            var current = snapshot.Count > 0
                ? snapshot[^1]
                : new MetricsSampleDto(DateTime.UtcNow, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0);

            return new MetricsOverviewDto(
                ProcessorCount: Environment.ProcessorCount,
                Current: current,
                History: snapshot);
        }

        public RuntimeGcMetricsDto GetRuntimeGcMetrics()
        {
            using var proc = Process.GetCurrentProcess();
            var gcInfo = GC.GetGCMemoryInfo();
            var genInfo = gcInfo.GenerationInfo;
            var lohBytes = genInfo.Length > 3 ? genInfo[3].SizeAfterBytes : 0L;

            return new RuntimeGcMetricsDto(
                TimestampUtc: DateTime.UtcNow,
                TotalAllocatedBytes: GC.GetTotalAllocatedBytes(precise: false),
                GcHeapMb: Math.Round(gcInfo.HeapSizeBytes / (1024.0 * 1024.0), 3),
                GcCommittedMb: Math.Round(gcInfo.TotalCommittedBytes / (1024.0 * 1024.0), 3),
                GcLohMb: Math.Round(lohBytes / (1024.0 * 1024.0), 3),
                Gen0Collections: GC.CollectionCount(0),
                Gen1Collections: GC.CollectionCount(1),
                Gen2Collections: GC.CollectionCount(2),
                GcPauseTimePct: Math.Round(gcInfo.PauseTimePercentage, 3),
                ThreadPoolThreads: ThreadPool.ThreadCount,
                ThreadPoolPendingWorkItems: ThreadPool.PendingWorkItemCount,
                ProcessThreads: proc.Threads.Count,
                WorkingSetMb: Math.Round(proc.WorkingSet64 / (1024.0 * 1024.0), 2));
        }

        protected override async Task ExecuteAsync(CancellationToken stoppingToken)
        {
            if (metricsState?.IsEnabled ?? true)
            {
                lock (_lock)
                {
                    SampleOnceLocked();
                }
            }

            using var timer = new PeriodicTimer(SampleInterval);
            try
            {
                while (await timer.WaitForNextTickAsync(stoppingToken).ConfigureAwait(false))
                {
                    if (!(metricsState?.IsEnabled ?? true))
                    {
                        continue;
                    }

                    lock (_lock)
                    {
                        SampleOnceLocked();
                    }
                }
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                logger.LogDebug("SystemMetricsService stopped.");
            }
        }

        private void SampleOnceLocked()
        {
            var now = DateTime.UtcNow;
            using var proc = Process.GetCurrentProcess();
            var cpuTime = proc.TotalProcessorTime;
            var workingSetMb = Math.Round(proc.WorkingSet64 / (1024.0 * 1024.0), 2);
            var managedMb = Math.Round(GC.GetTotalMemory(false) / (1024.0 * 1024.0), 2);

            var (dnsTotal, dnsBlocked) = dnsListenService.GetQueryCounters();
            var ingress = edgeService.GetStatusSnapshot().Stats;

            double cpuPercent = 0;
            double dnsQps = 0;
            double dnsBlockedQps = 0;
            double ingressTxBps = 0;
            double ingressRxBps = 0;

            if (_hasPrev)
            {
                var elapsedSecs = Math.Max(0.2, (now - _prevTimestampUtc).TotalSeconds);
                var cpuDeltaMs = Math.Max(0, (cpuTime - _prevCpuTime).TotalMilliseconds);
                cpuPercent = Math.Clamp(
                    (cpuDeltaMs / (elapsedSecs * 1000.0 * Math.Max(1, Environment.ProcessorCount))) * 100.0,
                    0.0,
                    100.0);

                dnsQps = Math.Max(0, dnsTotal - _prevDnsTotal) / elapsedSecs;
                dnsBlockedQps = Math.Max(0, dnsBlocked - _prevDnsBlocked) / elapsedSecs;
                ingressTxBps = (ingress.BytesTx >= _prevIngressTx ? ingress.BytesTx - _prevIngressTx : 0) / elapsedSecs;
                ingressRxBps = (ingress.BytesRx >= _prevIngressRx ? ingress.BytesRx - _prevIngressRx : 0) / elapsedSecs;
            }

            _prevCpuTime = cpuTime;
            _prevTimestampUtc = now;
            _prevDnsTotal = dnsTotal;
            _prevDnsBlocked = dnsBlocked;
            _prevIngressTx = ingress.BytesTx;
            _prevIngressRx = ingress.BytesRx;
            _hasPrev = true;

            var sample = new MetricsSampleDto(
                TimestampUtc: now,
                CpuPercent: Math.Round(cpuPercent, 2),
                MemoryWorkingSetMb: workingSetMb,
                MemoryManagedMb: managedMb,
                DnsQps: Math.Round(dnsQps, 2),
                DnsBlockedQps: Math.Round(dnsBlockedQps, 2),
                DnsTotalQueries: dnsTotal,
                DnsBlockedQueries: dnsBlocked,
                IngressTxBytesPerSec: Math.Round(ingressTxBps, 1),
                IngressRxBytesPerSec: Math.Round(ingressRxBps, 1),
                IngressActiveTcp: ingress.ActiveTcpConns,
                IngressActiveUdp: ingress.ActiveUdpSessions,
                IngressTotalBytesTx: ingress.BytesTx,
                IngressTotalBytesRx: ingress.BytesRx,
                IngressDrops: ingress.RouteDrops);

            if (_history.Count >= MaxSamples)
            {
                _history.Dequeue();
            }
            _history.Enqueue(sample);
        }
    }
}
