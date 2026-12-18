using System.Net;
using System.Text.Json;
using System.Text.Json.Serialization;
using ARSoft.Tools.Net;
using ARSoft.Tools.Net.Dns;
using Mendako.Middleware;
using Mendako.Services;

namespace Mendako.Endpoints
{
    public static class DnsOverHttpsEndpoints
    {
        private static readonly JsonSerializerOptions DohJsonSerializerOptions = new()
        {
            PropertyNamingPolicy = null,
            DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        };

        public static IEndpointRouteBuilder MapDoH(this IEndpointRouteBuilder app)
        {
            if (app is IApplicationBuilder appBuilder)
            {
                appBuilder.UseMiddleware<DohEnabledMiddleware>();
                appBuilder.Use(HandleDnsJsonMiddlewareAsync);
            }

            var resolver = app.ServiceProvider.GetRequiredService<DnsListenService>();

            app.MapDnsOverHttps("/dns-query", (query, context, cancellationToken) =>
                resolver.ProcessDohQueryAsync(
                    query,
                    ResolveClientEndPointOverride(context, query.RemoteEndpoint),
                    ResolveRequestHost(context),
                    requestToken: null,
                    cancellationToken),
                enableQueryPooling: true);

            app.MapDnsOverHttps("/{clientToken}/dns-query", (query, context, cancellationToken) =>
                resolver.ProcessDohQueryAsync(
                    query,
                    ResolveClientEndPointOverride(context, query.RemoteEndpoint),
                    ResolveRequestHost(context),
                    context.GetRouteValue("clientToken")?.ToString(),
                    cancellationToken),
                enableQueryPooling: true);

            return app;
        }

        private static IPEndPoint? ResolveClientEndPointOverride(HttpContext context, IPEndPoint current)
        {
            if (!IPAddress.IsLoopback(current.Address))
            {
                return current.Address.IsIPv4MappedToIPv6
                    ? new IPEndPoint(current.Address.MapToIPv4(), current.Port)
                    : null;
            }

            if (context.Request.Headers.TryGetValue("X-Real-IP", out var realIpHeader)
                && IPAddress.TryParse(realIpHeader.ToString().Trim(), out var parsedReal))
            {
                return new IPEndPoint(parsedReal.IsIPv4MappedToIPv6 ? parsedReal.MapToIPv4() : parsedReal, current.Port);
            }

            if (context.Request.Headers.TryGetValue("X-Forwarded-For", out var xffHeader))
            {
                var first = xffHeader.ToString().Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).FirstOrDefault();
                if (!string.IsNullOrEmpty(first) && IPAddress.TryParse(first, out var parsedXff))
                {
                    return new IPEndPoint(parsedXff.IsIPv4MappedToIPv6 ? parsedXff.MapToIPv4() : parsedXff, current.Port);
                }
            }

            return null;
        }

        private static string? ResolveRequestHost(HttpContext context)
        {
            if (context.Request.Headers.TryGetValue("X-Forwarded-Host", out var forwardedHost))
            {
                var first = forwardedHost.ToString().Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).FirstOrDefault();
                if (!string.IsNullOrWhiteSpace(first))
                {
                    return first;
                }
            }

            return context.Request.Host.HasValue ? context.Request.Host.Value : null;
        }

        private static IPAddress ResolveClientIp(HttpContext context)
        {
            var direct = context.Connection.RemoteIpAddress;
            if (direct is not null && !IPAddress.IsLoopback(direct))
            {
                return direct.IsIPv4MappedToIPv6 ? direct.MapToIPv4() : direct;
            }

            if (context.Request.Headers.TryGetValue("X-Real-IP", out var realIpHeader)
                && IPAddress.TryParse(realIpHeader.ToString().Trim(), out var parsedReal))
            {
                return parsedReal.IsIPv4MappedToIPv6 ? parsedReal.MapToIPv4() : parsedReal;
            }

            if (context.Request.Headers.TryGetValue("X-Forwarded-For", out var xffHeader))
            {
                var first = xffHeader.ToString().Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).FirstOrDefault();
                if (!string.IsNullOrWhiteSpace(first) && IPAddress.TryParse(first, out var parsedXff))
                {
                    return parsedXff.IsIPv4MappedToIPv6 ? parsedXff.MapToIPv4() : parsedXff;
                }
            }

            return direct ?? IPAddress.Loopback;
        }

        private static Task HandleDnsJsonMiddlewareAsync(HttpContext context, RequestDelegate next)
        {
            if (!TryExtractClientTokenForDohJson(context, out var clientToken))
            {
                return next(context);
            }

            return HandleDnsJsonCoreAsync(context, clientToken);
        }

        private static async Task HandleDnsJsonCoreAsync(HttpContext context, string? clientToken)
        {

            var nameRaw = context.Request.Query["name"].ToString().Trim();
            if (string.IsNullOrWhiteSpace(nameRaw))
            {
                context.Response.StatusCode = StatusCodes.Status400BadRequest;
                context.Response.ContentType = "application/dns-json; charset=utf-8";
                await context.Response.WriteAsync("{\"Status\":1,\"Comment\":\"Missing required 'name' query parameter.\"}", context.RequestAborted)
                    .ConfigureAwait(false);
                return;
            }

            DomainName domainName;
            try
            {
                domainName = DomainName.Parse(nameRaw);
            }
            catch (Exception)
            {
                context.Response.StatusCode = StatusCodes.Status400BadRequest;
                context.Response.ContentType = "application/dns-json; charset=utf-8";
                await context.Response.WriteAsync("{\"Status\":1,\"Comment\":\"Invalid domain name.\"}", context.RequestAborted)
                    .ConfigureAwait(false);
                return;
            }

            if (!TryParseRecordType(context.Request.Query["type"].ToString(), out var recordType))
            {
                context.Response.StatusCode = StatusCodes.Status400BadRequest;
                context.Response.ContentType = "application/dns-json; charset=utf-8";
                await context.Response.WriteAsync("{\"Status\":1,\"Comment\":\"Invalid DNS record type.\"}", context.RequestAborted)
                    .ConfigureAwait(false);
                return;
            }

            var cdFlag = ParseQueryBool(context.Request.Query["cd"].ToString());
            var doFlag = ParseQueryBool(context.Request.Query["do"].ToString());

            var queryMsg = new DnsMessage
            {
                IsRecursionDesired = true,
                IsCheckingDisabled = cdFlag,
                IsEDnsEnabled = true,
                IsDnsSecOk = doFlag,
            };
            queryMsg.Questions.Add(new DnsQuestion(domainName, recordType, RecordClass.INet));

            var provider = context.RequestServices;
            var resolver = provider.GetRequiredService<DnsListenService>();
            var remoteIp = ResolveClientIp(context);
            var requestHost = ResolveRequestHost(context);

            var responseBase = await resolver.ProcessMessage(
                queryMsg,
                new IPEndPoint(remoteIp, context.Connection.RemotePort),
                requestHost,
                clientToken,
                context.RequestAborted).ConfigureAwait(false);

            if (responseBase is not DnsMessage responseMsg)
            {
                context.Response.StatusCode = StatusCodes.Status502BadGateway;
                return;
            }

            var payload = new DohJsonResponse(
                Status: (int)responseMsg.ReturnCode,
                TC: responseMsg.IsTruncated,
                RD: responseMsg.IsRecursionDesired,
                RA: responseMsg.IsRecursionAllowed,
                AD: responseMsg.IsAuthenticData,
                CD: responseMsg.IsCheckingDisabled,
                Question: responseMsg.Questions
                    .Select(q => new DohJsonQuestion(FormatDomainName(q.Name), (int)q.RecordType))
                    .ToList(),
                Answer: responseMsg.AnswerRecords.Count > 0
                    ? responseMsg.AnswerRecords.Select(ToDohJsonRecord).ToList()
                    : null,
                Authority: responseMsg.AnswerRecords.Count == 0 && responseMsg.AuthorityRecords.Count > 0
                    ? responseMsg.AuthorityRecords.Select(ToDohJsonRecord).ToList()
                    : null);

            context.Response.StatusCode = StatusCodes.Status200OK;
            context.Response.ContentType = "application/dns-json; charset=utf-8";
            await JsonSerializer.SerializeAsync(context.Response.Body, payload, DohJsonSerializerOptions, context.RequestAborted)
                .ConfigureAwait(false);
        }

        private static bool TryExtractClientTokenForDohJson(HttpContext context, out string? clientToken)
        {
            clientToken = null;
            if (!HttpMethods.IsGet(context.Request.Method))
            {
                return false;
            }

            var path = context.Request.Path;
            if (!DohEnabledMiddleware.IsDohPath(path))
            {
                return false;
            }

            // RFC 8484 wire GET uses ?dns=...; JSON API uses ?name=... or Accept: application/dns-json
            if (context.Request.Query.ContainsKey("dns"))
            {
                return false;
            }

            var acceptsJson = context.Request.Headers.Accept
                .Any(h => h is not null && h.Contains("application/dns-json", StringComparison.OrdinalIgnoreCase));
            var hasNameParam = context.Request.Query.ContainsKey("name");
            if (!acceptsJson && !hasNameParam)
            {
                return false;
            }

            var pathValue = path.Value ?? string.Empty;
            if (!pathValue.Equals("/dns-query", StringComparison.OrdinalIgnoreCase)
                && pathValue.EndsWith("/dns-query", StringComparison.OrdinalIgnoreCase))
            {
                var token = pathValue[..^"/dns-query".Length].Trim('/');
                if (!string.IsNullOrEmpty(token))
                {
                    clientToken = token;
                }
            }

            return true;
        }

        private static bool TryParseRecordType(string raw, out RecordType recordType)
        {
            var trimmed = raw.Trim();
            if (string.IsNullOrEmpty(trimmed))
            {
                recordType = RecordType.A;
                return true;
            }

            if (ushort.TryParse(trimmed, out var numeric) && numeric > 0)
            {
                recordType = (RecordType)numeric;
                return true;
            }

            if (Enum.TryParse<RecordType>(trimmed, ignoreCase: true, out var parsed) && parsed != RecordType.Invalid)
            {
                recordType = parsed;
                return true;
            }

            recordType = RecordType.Invalid;
            return false;
        }

        private static bool ParseQueryBool(string raw) =>
            string.Equals(raw.Trim(), "true", StringComparison.OrdinalIgnoreCase)
            || string.Equals(raw.Trim(), "1", StringComparison.Ordinal);

        private static string FormatDomainName(DomainName name)
        {
            var text = name.ToString();
            return text.EndsWith('.') ? text : $"{text}.";
        }

        private static DohJsonRecord ToDohJsonRecord(DnsRecordBase record)
        {
            var data = record switch
            {
                ARSoft.Tools.Net.Dns.ARecord a => a.Address.ToString(),
                ARSoft.Tools.Net.Dns.AaaaRecord aaaa => aaaa.Address.ToString(),
                ARSoft.Tools.Net.Dns.CNameRecord cname => FormatDomainName(cname.CanonicalName),
                ARSoft.Tools.Net.Dns.PtrRecord ptr => FormatDomainName(ptr.PointerDomainName),
                ARSoft.Tools.Net.Dns.NsRecord ns => FormatDomainName(ns.NameServer),
                ARSoft.Tools.Net.Dns.MxRecord mx => $"{mx.Preference} {FormatDomainName(mx.ExchangeDomainName)}",
                ARSoft.Tools.Net.Dns.TxtRecord txt => $"\"{txt.TextData}\"",
                ARSoft.Tools.Net.Dns.UnknownRecord { RecordType: RecordType.Txt } unkTxt when Mendako.Dns.DnsRecordHelper.TryExtractTxtText(unkTxt, out var txtVal) => $"\"{txtVal}\"",
                ARSoft.Tools.Net.Dns.SoaRecord soa => $"{FormatDomainName(soa.MasterName)} {FormatDomainName(soa.ResponsibleName)} {soa.SerialNumber} {soa.RefreshInterval} {soa.RetryInterval} {soa.ExpireInterval} {soa.NegativeCachingTTL}",
                ARSoft.Tools.Net.Dns.SrvRecord srv => $"{srv.Priority} {srv.Weight} {srv.Port} {FormatDomainName(srv.Target)}",
                ARSoft.Tools.Net.Dns.CAARecord caa => $"{caa.Flags} {caa.Tag} \"{caa.Value}\"",
                _ => ExtractRdataFallback(record),
            };

            return new DohJsonRecord(
                name: FormatDomainName(record.Name),
                type: (int)record.RecordType,
                TTL: record.TimeToLive,
                data: data);
        }

        private static string ExtractRdataFallback(DnsRecordBase record)
        {
            var text = record.ToString() ?? string.Empty;
            var parts = text.Split([' ', '\t'], 5, StringSplitOptions.RemoveEmptyEntries);
            return parts.Length == 5 ? parts[4] : text;
        }

        private sealed record DohJsonResponse(
            int Status,
            bool TC,
            bool RD,
            bool RA,
            bool AD,
            bool CD,
            List<DohJsonQuestion> Question,
            List<DohJsonRecord>? Answer,
            List<DohJsonRecord>? Authority);

        private sealed record DohJsonQuestion(string name, int type);

        private sealed record DohJsonRecord(string name, int type, int TTL, string data);
    }
}
