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
}
