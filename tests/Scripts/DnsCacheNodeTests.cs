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
    }
}
