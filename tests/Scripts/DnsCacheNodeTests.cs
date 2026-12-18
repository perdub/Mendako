using System.Net;
using ARSoft.Tools.Net;
using ARSoft.Tools.Net.Dns;
using Mendako.Dns;
using Mendako.Scripts.Default.Dns;
using Mendako.Scripts.Interfaces;
using Microsoft.Extensions.Logging.Abstractions;

namespace tests.Scripts
{
    public class DnsCacheNodeTests
    {
        private sealed class CountingDownstreamScript : DnsScript
        {
            private int _calls;

            public Func<DnsContext, DnsMessage>? Responder { get; set; }

            public int Calls => Volatile.Read(ref _calls);

            public override ValueTask Process(DnsContext dnsContext, CancellationToken cancellationToken = default)
            {
                Interlocked.Increment(ref _calls);
                if (Responder is not null)
                {
                    dnsContext.Response = Responder(dnsContext);
                }
                return ValueTask.CompletedTask;
            }
        }

        private static DnsContext CreateContext(string qName, RecordType type = RecordType.A, bool dnsSecOk = false)
        {
            var req = new DnsMessage
            {
                IsRecursionDesired = true,
            };
            if (dnsSecOk)
            {
                req.IsEDnsEnabled = true;
                req.IsDnsSecOk = true;
            }
            req.Questions.Add(new DnsQuestion(DomainName.Parse(qName), type, RecordClass.INet));

            var args = new QueryReceivedEventArgs(req, TransportProtocol.Udp, new IPEndPoint(IPAddress.Loopback, 5300));
            return new DnsContext(args)
            {
                Request = req,
            };
        }

        [Fact]
        public async Task L1FastPath_CompletesSynchronously_And_Preserves0x20Casing()
        {
            using var cache = new DnsCacheNode(NullLogger<DnsCacheNode>.Instance)
            {
                MinTtlSeconds = 60,
                MaxTtlSeconds = 300,
                EagerRefreshPercent = 85,
                AutoRefreshHotEnabled = true,
            };

            var downstream = new CountingDownstreamScript
            {
                Responder = ctx =>
                {
                    var q = ctx.Request.Questions[0];
                    var resp = ctx.CreateResponse(ReturnCode.NoError);
                    resp.AnswerRecords.Add(new ARecord(q.Name, 120, IPAddress.Parse("93.184.216.34")));
                    resp.AuthorityRecords.Add(new SoaRecord(
                        q.Name,
                        120,
                        DomainName.Parse("ns1.example.com"),
                        DomainName.Parse("hostmaster.example.com"),
                        1, 60, 60, 60, 60));
                    return resp;
                },
            };

            cache.Next = downstream;
            await cache.Init();

            // 1. Cold query (mixed case 1)
            var ctx1 = CreateContext("Example.COM");
            await cache.Process(ctx1);

            Assert.Equal(1, downstream.Calls);
            Assert.True(ctx1.SkipCasingRestore);
            Assert.NotNull(ctx1.Response);
            Assert.Single(ctx1.Response.AnswerRecords);
            Assert.Equal("Example.COM", ctx1.Response.AnswerRecords[0].Name.ToString().TrimEnd('.'));
            Assert.Equal("Example.COM", ctx1.Response.AuthorityRecords[0].Name.ToString().TrimEnd('.'));

            // 2. Hot query with different 0x20 casing must hit L1 synchronously without hitting downstream
            var ctx2 = CreateContext("eXaMpLe.cOm");
            var vt = cache.Process(ctx2);

            Assert.True(vt.IsCompletedSuccessfully);
            await vt;

            Assert.Equal(1, downstream.Calls);
            Assert.True(ctx2.SkipCasingRestore);
            Assert.NotNull(ctx2.Response);
            Assert.Equal("eXaMpLe.cOm", ctx2.Response.Questions[0].Name.ToString().TrimEnd('.'));
            Assert.Equal("eXaMpLe.cOm", ctx2.Response.AnswerRecords[0].Name.ToString().TrimEnd('.'));
            Assert.Equal("eXaMpLe.cOm", ctx2.Response.AuthorityRecords[0].Name.ToString().TrimEnd('.'));
        }

        [Fact]
        public async Task L1Cache_DoesNotServeUncachedNegativeResponses_WhenDisabled()
        {
            using var cache = new DnsCacheNode(NullLogger<DnsCacheNode>.Instance)
            {
                CacheNegativeResponses = false,
            };

            var downstream = new CountingDownstreamScript
            {
                Responder = ctx => ctx.CreateResponse(ReturnCode.NxDomain),
            };
            cache.Next = downstream;
            await cache.Init();

            var ctx1 = CreateContext("missing.example.org");
            await cache.Process(ctx1);
            var ctx2 = CreateContext("missing.example.org");
            await cache.Process(ctx2);

            Assert.Equal(2, downstream.Calls);
        }

        [Fact]
        public async Task L1Cache_DifferentiatesRecordTypeAndDnsSecOk()
        {
            using var cache = new DnsCacheNode(NullLogger<DnsCacheNode>.Instance);
            var downstream = new CountingDownstreamScript
            {
                Responder = ctx =>
                {
                    var q = ctx.Request.Questions[0];
                    var resp = ctx.CreateResponse(ReturnCode.NoError);
                    if (q.RecordType == RecordType.A)
                    {
                        resp.AnswerRecords.Add(new ARecord(q.Name, 60, IPAddress.Parse("1.2.3.4")));
                    }
                    else
                    {
                        resp.AnswerRecords.Add(new AaaaRecord(q.Name, 60, IPAddress.Parse("2001:db8::1")));
                    }
                    return resp;
                },
            };

            cache.Next = downstream;
            await cache.Init();

            var a1 = CreateContext("dual.example.net", RecordType.A, dnsSecOk: false);
            await cache.Process(a1);

            var aaaa = CreateContext("dual.example.net", RecordType.Aaaa, dnsSecOk: false);
            await cache.Process(aaaa);

            var aDnsSec = CreateContext("dual.example.net", RecordType.A, dnsSecOk: true);
            await cache.Process(aDnsSec);

            Assert.Equal(3, downstream.Calls);

            // Repeat A without DNSSEC -> L1 hit
            var aHit = CreateContext("DUAL.EXAMPLE.NET", RecordType.A, dnsSecOk: false);
            var vt = cache.Process(aHit);
            Assert.True(vt.IsCompletedSuccessfully);
            await vt;

            Assert.Equal(3, downstream.Calls);
            Assert.IsType<ARecord>(aHit.Response.AnswerRecords[0]);
        }

        [Fact]
        public async Task CacheNode_ClampsUpstreamTtlsToMinAndMax_OnMissAndHit()
        {
            using var cache = new DnsCacheNode(NullLogger<DnsCacheNode>.Instance)
            {
                MinTtlSeconds = 30,
                MaxTtlSeconds = 300,
                AutoRefreshHotEnabled = false,
            };

            var downstream = new CountingDownstreamScript
            {
                Responder = ctx =>
                {
                    var q = ctx.Request.Questions[0];
                    var resp = ctx.CreateResponse(ReturnCode.NoError);
                    if (q.Name.ToString().StartsWith("low.", StringComparison.OrdinalIgnoreCase))
                    {
                        resp.AnswerRecords.Add(new ARecord(q.Name, 0, IPAddress.Parse("10.0.0.1")));
                    }
                    else
                    {
                        resp.AnswerRecords.Add(new ARecord(q.Name, 7200, IPAddress.Parse("10.0.0.2")));
                    }
                    return resp;
                },
            };

            cache.Next = downstream;
            await cache.Init();

            // Too-low TTL (0) must be clamped up to MinTtlSeconds (30) on both miss and hit
            var lowMiss = CreateContext("low.example.org");
            await cache.Process(lowMiss);
            Assert.Equal(30, lowMiss.Response.AnswerRecords[0].TimeToLive);

            var lowHit = CreateContext("low.example.org");
            await cache.Process(lowHit);
            Assert.Equal(1, downstream.Calls);
            Assert.InRange(lowHit.Response.AnswerRecords[0].TimeToLive, 28, 30);

            // Too-high TTL (7200) must be clamped down to MaxTtlSeconds (300) on both miss and hit
            var highMiss = CreateContext("high.example.org");
            await cache.Process(highMiss);
            Assert.Equal(300, highMiss.Response.AnswerRecords[0].TimeToLive);

            var highHit = CreateContext("high.example.org");
            await cache.Process(highHit);
            Assert.Equal(2, downstream.Calls);
            Assert.InRange(highHit.Response.AnswerRecords[0].TimeToLive, 298, 300);
        }

        [Fact]
        public async Task TtlManager_RewritesPreEncodedCacheHitWireResponse_And_DnsSecRecords()
        {
            using var cache = new DnsCacheNode(NullLogger<DnsCacheNode>.Instance)
            {
                MinTtlSeconds = 60,
                MaxTtlSeconds = 3600,
                AutoRefreshHotEnabled = false,
            };

            var downstream = new CountingDownstreamScript
            {
                Responder = ctx =>
                {
                    var q = ctx.Request.Questions[0];
                    var resp = ctx.CreateResponse(ReturnCode.NoError);
                    resp.AnswerRecords.Add(new ARecord(q.Name, 1200, IPAddress.Parse("93.184.216.34")));
                    return resp;
                },
            };

            cache.Next = downstream;
            await cache.Init();

            var ttlMgr = new DnsTtlManager
            {
                MaxTtl = 90,
                Next = cache,
            };

            // Build wire request so RawPacketBytes is populated and CanUsePreEncodedResponse is enabled
            var encodedQuery = BuildRawQueryPacket(0x1234, "wire.example.com", RecordType.A, withEdns: true);

            static DnsContext BuildAllowPreEncodedContext(byte[] raw)
            {
                var parsed = DnsMessage.Parse(raw);
                typeof(DnsMessageBase).GetProperty(nameof(DnsMessageBase.RawPacketBytes))!
                    .SetValue(parsed, new ReadOnlyMemory<byte>(raw));
                var args = new QueryReceivedEventArgs(parsed, TransportProtocol.Udp, new IPEndPoint(IPAddress.Loopback, 5353));
                return new DnsContext(args, allowPreEncoded: true);
            }

            // 1. Cache miss goes through DnsTtlManager via DnsContext.Response
            var missCtx = BuildAllowPreEncodedContext(encodedQuery);
            await ttlMgr.Process(missCtx);
            Assert.NotNull(missCtx.Response);
            Assert.Equal(90, missCtx.Response.AnswerRecords[0].TimeToLive);

            // 2. Cache hit uses pre-encoded wire fast-path; DnsTtlManager must rewrite wire TTLs to <= 90 (OPT preserved)
            var hitCtx = BuildAllowPreEncodedContext(encodedQuery);
            await ttlMgr.Process(hitCtx);
            Assert.Equal(1, downstream.Calls);
            Assert.True(hitCtx.HasPreEncodedResponse);
            Assert.True(hitCtx.TryGetPreEncodedPayload(out var payload));
            var parsedHit = DnsMessage.Parse(payload.ToArray());
            Assert.Single(parsedHit.AnswerRecords);
            Assert.Equal(90, parsedHit.AnswerRecords[0].TimeToLive);
            Assert.True(parsedHit.IsEDnsEnabled);

            hitCtx.Clear();

            // 3. CloneRecord / DnsTtlManager must also rewrite DNSSEC & TLSA record TTLs
            var rrsig = new RrSigRecord(
                DomainName.Parse("sec.example.com"),
                RecordClass.INet,
                600,
                RecordType.A,
                DnsSecAlgorithm.RsaSha256,
                3,
                600,
                DateTime.UtcNow.AddDays(7),
                DateTime.UtcNow.AddDays(-1),
                12345,
                DomainName.Parse("example.com"),
                [1, 2, 3, 4]);
            var tlsa = new TlsaRecord(
                DomainName.Parse("_443._tcp.sec.example.com"),
                600,
                TlsaRecord.TlsaCertificateUsage.DaneEE,
                TlsaRecord.TlsaSelector.SubjectPublicKeyInfo,
                TlsaRecord.TlsaMatchingType.Sha256Hash,
                [5, 6, 7, 8]);

            var secCtx = CreateContext("sec.example.com");
            var secResp = secCtx.CreateResponse(ReturnCode.NoError);
            secResp.AnswerRecords.Add(rrsig);
            secResp.AdditionalRecords.Add(tlsa);
            secCtx.Response = secResp;

            var secTtlMgr = new DnsTtlManager { OverrideTtl = 45 };
            await secTtlMgr.Process(secCtx);

            Assert.Equal(45, secCtx.Response.AnswerRecords[0].TimeToLive);
            Assert.Equal(45, secCtx.Response.AdditionalRecords[0].TimeToLive);
        }

        private static byte[] BuildRawQueryPacket(ushort txId, string domain, RecordType type, bool withEdns)
        {
            var bytes = new List<byte>
            {
                (byte)(txId >> 8), (byte)txId,
                0x01, 0x00, // RD=1
                0x00, 0x01, // QDCOUNT=1
                0x00, 0x00, // ANCOUNT=0
                0x00, 0x00, // NSCOUNT=0
                0x00, (byte)(withEdns ? 1 : 0), // ARCOUNT
            };

            foreach (var label in domain.Split('.', StringSplitOptions.RemoveEmptyEntries))
            {
                bytes.Add((byte)label.Length);
                bytes.AddRange(System.Text.Encoding.ASCII.GetBytes(label));
            }
            bytes.Add(0); // root label
            bytes.Add((byte)((ushort)type >> 8));
            bytes.Add((byte)(ushort)type);
            bytes.Add(0x00);
            bytes.Add(0x01); // IN

            if (withEdns)
            {
                bytes.Add(0x00); // root name
                bytes.Add(0x00);
                bytes.Add(41); // OPT
                bytes.Add(0x04);
                bytes.Add(0xd0); // 1232 UDP payload
                bytes.AddRange([0x00, 0x00, 0x00, 0x00, 0x00, 0x00]); // ext rcode + ver + flags + rdlen
            }

            return [.. bytes];
        }
    }
}
