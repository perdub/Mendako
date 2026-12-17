#if ENABLE_METRICS
namespace Mendako.DTOs
{
    public sealed record MetricsSampleDto(
        DateTime TimestampUtc,
        double CpuPercent,
        double MemoryWorkingSetMb,
        double MemoryManagedMb,
        double DnsQps,
        double DnsBlockedQps,
        long DnsTotalQueries,
        long DnsBlockedQueries,
        double IngressTxBytesPerSec,
        double IngressRxBytesPerSec,
        ulong IngressActiveTcp,
        ulong IngressActiveUdp,
        ulong IngressTotalBytesTx,
        ulong IngressTotalBytesRx,
        ulong IngressDrops);

    public sealed record MetricsOverviewDto(
        int ProcessorCount,
        MetricsSampleDto Current,
        IReadOnlyList<MetricsSampleDto> History);

    public sealed record RuntimeGcMetricsDto(
        DateTime TimestampUtc,
        long TotalAllocatedBytes,
        double GcHeapMb,
        double GcCommittedMb,
        double GcLohMb,
        int Gen0Collections,
        int Gen1Collections,
        int Gen2Collections,
        double GcPauseTimePct,
        int ThreadPoolThreads,
        long ThreadPoolPendingWorkItems,
        int ProcessThreads,
        double WorkingSetMb);
}
#endif
