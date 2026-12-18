using System.Net;
using ARSoft.Tools.Net.Dns;
using Mendako.Dns;
using Mendako.Scripts.Attributes;
using Mendako.Scripts.Interfaces;

namespace Mendako.Scripts.Default.Dns
{
    /// <summary>
    /// Iterative recursive DNS resolver starting from IANA Root Hints (or custom root server IPs),
    /// supporting optional DNSSEC validation, 0x20 casing validation, and Fallback routing on failure.
    /// </summary>
    [ScriptNode(
        Name = "Recursive Resolver (Root Hints)",
        Category = "Resolvers",
        Description = "Performs full iterative recursive DNS resolution from IANA root servers (or custom root hints) with optional DNSSEC validation and Fallback.")]
    public sealed class DnsRecursiveResolver(ILogger<DnsRecursiveResolver> logger) : DnsScript
    {
        private readonly Lock _initLock = new();
        private RecursiveDnsResolver? _plainResolver;
        private DnsSecRecursiveDnsResolver? _dnsSecResolver;

        [Property(Name = "Validate DNSSEC", Description = "Validate DNSSEC signatures from root DS trust anchors (uses DnsSecRecursiveDnsResolver).")]
        public bool ValidateDnsSec { get; set; } = false;

        [Property(Name = "Query Timeout (ms)", Description = "Timeout per upstream referral query in milliseconds.")]
        public int QueryTimeoutMs { get; set; } = 3000;

        [Property(Name = "Max Referrals", Description = "Maximum iterative NS referral hops allowed per query.")]
        public int MaxReferrals { get; set; } = 20;

        [Property(Name = "Enable 0x20 Validation", Description = "Require mixed-case 0x20 query label echo from authoritative nameservers.")]
        public bool Enable0x20Validation { get; set; } = false;

        [Property(Name = "Response Validation", Description = "Verify returned records match the queried domain.")]
        public bool EnableResponseValidation { get; set; } = true;

        [Property(Name = "Custom Root Hints", Description = "Optional custom root server IPs (empty = built-in IANA root servers).")]
        public string[] CustomRootHints { get; set; } = [];

        [Property(Name = "Fallback", Description = "Optional branch invoked if recursive resolution fails or returns ServerFailure.")]
        public DnsScript? Fallback { get; set; }

        public override ValueTask Init()
        {
            BuildResolvers();
            return ValueTask.CompletedTask;
        }

        [NodeAction(Label = "Clear Cache", Description = "Flush the recursive resolver internal DNS cache.")]
        public void ClearCache()
        {
            _plainResolver?.ClearCache();
            _dnsSecResolver?.ClearCache();
        }

        public override async ValueTask Process(DnsContext dnsContext, CancellationToken cancellationToken = default)
        {
            var question = dnsContext.Request?.Questions.FirstOrDefault();
            if (question is null)
            {
                return;
            }

            if (_plainResolver is null && _dnsSecResolver is null)
            {
                BuildResolvers();
            }

            try
            {
                var response = await ResolveIterativeAsync(dnsContext, question, cancellationToken).ConfigureAwait(false);
                if (response is null)
                {
                    await HandleFailureAsync(dnsContext, cancellationToken).ConfigureAwait(false);
                    return;
                }

                dnsContext.ResolutionSource ??= "Recursive";
                dnsContext.Response = response;

                if (Next is not null)
                {
                    await Next.Process(dnsContext, cancellationToken).ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (DnsSecValidationException ex)
            {
                logger.LogDebug(ex, "DNSSEC validation failed during recursive resolution of {Domain}.", dnsContext.Domain);
                await HandleFailureAsync(dnsContext, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                logger.LogDebug(ex, "Recursive resolution failed for {Domain}.", dnsContext.Domain);
                await HandleFailureAsync(dnsContext, cancellationToken).ConfigureAwait(false);
            }
        }

        private async Task<DnsMessage?> ResolveIterativeAsync(
            DnsContext dnsContext,
            DnsQuestion question,
            CancellationToken cancellationToken)
        {
            var response = dnsContext.CreateResponse(ReturnCode.NoError);

            if (ValidateDnsSec)
            {
                var secResolver = _dnsSecResolver ?? throw new InvalidOperationException("DNSSEC recursive resolver is not initialized.");
                var secResult = await secResolver
                    .ResolveSecureAsync<DnsRecordBase>(question.Name, question.RecordType, question.RecordClass, cancellationToken)
                    .ConfigureAwait(false);

                if (secResult.ValidationResult == DnsSecValidationResult.Bogus)
                {
                    return null;
                }

                if (secResult.ValidationResult == DnsSecValidationResult.Signed
                    && (dnsContext.Request.IsAuthenticData || dnsContext.Request.IsDnsSecOk))
                {
                    response.IsAuthenticData = true;
                }

                if (secResult.Records is not null)
                {
                    response.AnswerRecords.AddRange(secResult.Records);
                }

                return response;
            }

            var resolver = _plainResolver ?? throw new InvalidOperationException("Recursive resolver is not initialized.");
            var records = await resolver
                .ResolveAsync<DnsRecordBase>(question.Name, question.RecordType, question.RecordClass, cancellationToken)
                .ConfigureAwait(false);

            if (records is null)
            {
                return null;
            }

            response.AnswerRecords.AddRange(records);
            return response;
        }

        private void BuildResolvers()
        {
            lock (_initLock)
            {
                var hintStore = BuildHintStore();
                var timeout = Math.Clamp(QueryTimeoutMs, 200, 30_000);
                var referrals = Math.Clamp(MaxReferrals, 2, 64);

                if (ValidateDnsSec)
                {
                    var sec = new DnsSecRecursiveDnsResolver(hintStore)
                    {
                        QueryTimeout = timeout,
                        MaximumReferralCount = referrals,
                        Is0x20ValidationEnabled = Enable0x20Validation,
                        IsResponseValidationEnabled = EnableResponseValidation,
                    };
                    _dnsSecResolver = sec;
                    _plainResolver = null;
                }
                else
                {
                    var plain = new RecursiveDnsResolver(hintStore)
                    {
                        QueryTimeout = timeout,
                        MaximumReferalCount = referrals,
                        Is0x20ValidationEnabled = Enable0x20Validation,
                        IsResponseValidationEnabled = EnableResponseValidation,
                    };
                    _plainResolver = plain;
                    _dnsSecResolver = null;
                }
            }
        }

        private IResolverHintStore BuildHintStore()
        {
            var staticHints = new StaticResolverHintStore();
            if (CustomRootHints is null || CustomRootHints.Length == 0)
            {
                return staticHints;
            }

            var parsedIps = new List<IPAddress>();
            foreach (var raw in CustomRootHints)
            {
                if (!string.IsNullOrWhiteSpace(raw) && IPAddress.TryParse(raw.Trim(), out var ip))
                {
                    parsedIps.Add(ip);
                }
            }

            return parsedIps.Count > 0
                ? new CustomRootHintStore(parsedIps, staticHints.RootKeys)
                : staticHints;
        }

        private async Task HandleFailureAsync(DnsContext dnsContext, CancellationToken cancellationToken)
        {
            if (Fallback is not null)
            {
                await Fallback.Process(dnsContext, cancellationToken).ConfigureAwait(false);
                return;
            }

            dnsContext.ResolutionSource ??= "Error";
            dnsContext.Response = dnsContext.CreateResponse(ReturnCode.ServerFailure);
        }

        private sealed class CustomRootHintStore(IReadOnlyList<IPAddress> servers, IReadOnlyList<DsRecord> keys) : IResolverHintStore
        {
            public IReadOnlyList<IPAddress> RootServers { get; } = servers;
            public IReadOnlyList<DsRecord> RootKeys { get; } = keys;
        }
    }
}
