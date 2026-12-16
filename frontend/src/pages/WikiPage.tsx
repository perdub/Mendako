import { useState } from 'react';
import { BookOpen, Check, Copy, Layers, Network, Route, Terminal } from 'lucide-react';

type WikiSectionId = 'basics' | 'filtering' | 'routing' | 'scripts';

interface CodeBlockProps {
  title: string;
  language: string;
  code: string;
}

function CodeBlock({ title, language, code }: CodeBlockProps) {
  const [copied, setCopied] = useState(false);

  const handleCopy = async () => {
    try {
      await navigator.clipboard.writeText(code);
      setCopied(true);
      window.setTimeout(() => setCopied(false), 1600);
    } catch {
      // Ignore clipboard failure in restricted contexts
    }
  };

  return (
    <div className="overflow-hidden rounded border border-[#2f2f2f] bg-[#141414]">
      <div className="flex items-center justify-between border-b border-[#262626] bg-[#1b1b1b] px-3 py-1.5 text-[11px]">
        <span className="font-medium text-zinc-300">{title}</span>
        <div className="flex items-center gap-2">
          <span className="rounded bg-[#252525] px-1.5 py-0.5 font-mono text-[10px] text-zinc-400">
            {language}
          </span>
          <button
            type="button"
            onClick={() => void handleCopy()}
            className="inline-flex items-center gap-1 rounded border border-[#3a3a3a] bg-[#202020] px-2 py-0.5 text-[11px] text-zinc-300 transition hover:border-[var(--accent)] hover:text-white"
          >
            {copied ? (
              <>
                <Check className="h-3 w-3 text-emerald-400" />
                <span>Copied</span>
              </>
            ) : (
              <>
                <Copy className="h-3 w-3" />
                <span>Copy</span>
              </>
            )}
          </button>
        </div>
      </div>
      <pre className="overflow-x-auto p-3 font-mono text-xs leading-relaxed text-zinc-200">
        <code>{code}</code>
      </pre>
    </div>
  );
}

const SECTIONS: {
  id: WikiSectionId;
  title: string;
  subtitle: string;
  icon: typeof BookOpen;
}[] = [
  {
    id: 'basics',
    title: '1. Базовая настройка DNS',
    subtitle: 'Порты, дефолтный граф, зоны и проверка',
    icon: Layers,
  },
  {
    id: 'filtering',
    title: '2. Фильтрация и клиенты',
    subtitle: 'Виртуальные списки, DoH/DoT/DoQ-токены',
    icon: Network,
  },
  {
    id: 'routing',
    title: '3. Роутинг, SNI Proxy и туннели',
    subtitle: 'Regex-маршруты, Tor/Nginx, L4-туннели',
    icon: Route,
  },
  {
    id: 'scripts',
    title: '4. Кастомные C#-скрипты',
    subtitle: 'Свои ноды, HttpClientFactory и комплексные схемы',
    icon: Terminal,
  },
];

export function WikiPage() {
  const [activeSection, setActiveSection] = useState<WikiSectionId>('basics');

  return (
    <div className="flex min-h-0 flex-1 overflow-hidden bg-[#1e1e1e] text-[#cccccc]">
      {/* Left navigation */}
      <aside className="hidden w-72 shrink-0 flex-col border-r border-[#2b2b2b] bg-[#181818] p-3 md:flex">
        <div className="mb-3 flex items-center gap-2 border-b border-[#2b2b2b] pb-3">
          <BookOpen className="h-4 w-4 text-[var(--accent)]" />
          <div>
            <h2 className="text-xs font-semibold uppercase tracking-wider text-white">
              Mendako Wiki
            </h2>
            <p className="text-[11px] text-zinc-500">
              Гайды от базы до C#-скриптов
            </p>
          </div>
        </div>

        <nav className="space-y-1.5">
          {SECTIONS.map((sec) => {
            const Icon = sec.icon;
            const active = activeSection === sec.id;
            return (
              <button
                key={sec.id}
                type="button"
                onClick={() => setActiveSection(sec.id)}
                className={`flex w-full items-start gap-2.5 rounded border px-2.5 py-2 text-left transition ${
                  active
                    ? 'border-[var(--accent)] bg-[#23272b] text-white'
                    : 'border-transparent text-zinc-400 hover:bg-[#222222] hover:text-zinc-200'
                }`}
              >
                <Icon className={`mt-0.5 h-4 w-4 shrink-0 ${active ? 'text-[var(--accent)]' : 'text-zinc-500'}`} />
                <div className="min-w-0">
                  <div className="text-xs font-medium">{sec.title}</div>
                  <div className="truncate text-[11px] text-zinc-500">{sec.subtitle}</div>
                </div>
              </button>
            );
          })}
        </nav>
      </aside>

      {/* Mobile selector + main content */}
      <main className="min-h-0 flex-1 overflow-y-auto p-5 md:p-7">
        <div className="mx-auto max-w-4xl space-y-6">
          <div className="flex flex-wrap gap-1.5 md:hidden">
            {SECTIONS.map((sec) => (
              <button
                key={sec.id}
                type="button"
                onClick={() => setActiveSection(sec.id)}
                className={`rounded border px-2.5 py-1.5 text-xs font-medium ${
                  activeSection === sec.id
                    ? 'border-[var(--accent)] bg-[var(--accent)] text-[var(--accent-fg)]'
                    : 'border-[#333] bg-[#181818] text-zinc-300'
                }`}
              >
                {sec.title}
              </button>
            ))}
          </div>

          {activeSection === 'basics' && (
            <section className="space-y-5">
              <header className="border-b border-[#2b2b2b] pb-3">
                <h1 className="text-lg font-semibold text-white">1. Быстрый старт и базовый DNS-пайплайн</h1>
                <p className="mt-1 text-xs text-zinc-400">
                  Минимальная конфигурация для запуска резолвера (UDP/TCP, DoT, DoH, DoQ) и локальных DNS-зон.
                </p>
              </header>

              <div className="rounded border border-[#2b2b2b] bg-[#181818] p-4 text-xs leading-relaxed text-zinc-300 space-y-2.5">
                <h3 className="font-semibold text-white">Шаг 1. Порты и TLS-сертификат</h3>
                <ul className="list-disc space-y-1.5 pl-5 text-zinc-400">
                  <li>
                    В разделе <span className="text-white">Certificates</span> сгенерируй ACME (Let&apos;s Encrypt DNS-01/HTTP-01) или самоподписанный сертификат для домена вроде{' '}
                    <code className="rounded bg-[#252525] px-1 py-0.5 text-zinc-200">dns.example.com</code> и отметь его как основной.
                  </li>
                  <li>
                    В разделе <span className="text-white">Settings → DNS Listener</span> включи нужные транспорты: <code className="text-zinc-200">53/udp+tcp</code> (Plain DNS),{' '}
                    <code className="text-zinc-200">853/tcp</code> (DoT), <code className="text-zinc-200">853/udp</code> (DoQ) и <code className="text-zinc-200">DoH</code> (<code className="text-zinc-200">/dns-query</code>).
                  </li>
                  <li>
                    В продакшене отключай <code className="text-zinc-200">dns_query_logging</code> при высокой нагрузке (включай только на время отладки).
                  </li>
                </ul>
              </div>

              <div className="rounded border border-[#2b2b2b] bg-[#181818] p-4 text-xs leading-relaxed text-zinc-300 space-y-2.5">
                <h3 className="font-semibold text-white">Шаг 2. Базовая цепочка графа (<code className="text-emerald-400">DNS Pipeline</code>)</h3>
                <p className="text-zinc-400">
                  Рекомендуемый порядок узлов слева направо:
                </p>
                <div className="rounded border border-[#2f2f2f] bg-[#141414] p-3 font-mono text-[11px] text-emerald-300">
                  DNS Enter ➔ Anti-Amplification (Force TCP &gt;100B) ➔ Authoritative DNS (Zones) [Fallback] ➔ DNS Cache (FusionCache) ➔ Multi-Upstream Resolver (DoT/DoH/UDP)
                </div>
                <ul className="list-disc space-y-1 pl-5 text-zinc-400">
                  <li><span className="text-zinc-200">Anti-Amplification (Force TCP)</span> — защищает от UDP-амплификации, выставляя флаг <code className="text-zinc-200">TC=1</code> на крупных ответах или запросах <code className="text-zinc-200">ANY/DNSKEY</code>.</li>
                  <li><span className="text-zinc-200">Authoritative DNS (Zones)</span> — отвечает сразу за домены из раздела <span className="text-white">DNS Zones</span>, а неизвестные передаёт в выход <code className="text-zinc-200">Fallback</code>.</li>
                  <li><span className="text-zinc-200">DNS Cache (FusionCache)</span> — двухуровневый L1 + FusionCache кэш с сохранением 0x20-регистра, Fail-Safe и Eager Refresh (85% TTL).</li>
                </ul>
              </div>

              <CodeBlock
                title="Проверка работы (Plain / DoT / DoH / DoQ)"
                language="bash"
                code={`# 1. Проверка Plain DNS и сохранения регистра (0x20):
dig @127.0.0.1 ExAmPlE.CoM A

# 2. Проверка DNS-over-TLS (DoT :853):
kdig -d @dns.example.com +tls-ca +tls-host=dns.example.com cloudflare.com A

# 3. Проверка DNS-over-QUIC (DoQ :853):
kdig @dns.example.com +quic +tls-host=dns.example.com cloudflare.com A

# 4. Проверка DNS-over-HTTPS (DoH):
curl -H 'accept: application/dns-json' 'https://dns.example.com/dns-query?name=cloudflare.com&type=A'`}
              />
            </section>
          )}

          {activeSection === 'filtering' && (
            <section className="space-y-5">
              <header className="border-b border-[#2b2b2b] pb-3">
                <h1 className="text-lg font-semibold text-white">2. Виртуальные списки, фильтрация и доступ клиентов</h1>
                <p className="mt-1 text-xs text-zinc-400">
                  Блокировка рекламы/трекеров через списки доменов и разделение прав доступа по клиентам.
                </p>
              </header>

              <div className="rounded border border-[#2b2b2b] bg-[#181818] p-4 text-xs leading-relaxed text-zinc-300 space-y-2.5">
                <h3 className="font-semibold text-white">Виртуальные списки (<code className="text-emerald-400">Domain Lists</code>)</h3>
                <p className="text-zinc-400">
                  В одном текстовом окне виртуального списка можно смешивать свои домены, ссылки на внешние блоклисты, ссылки на другие списки и комментарии с тегами <code className="text-zinc-200"># @section ...</code> для быстрой навигации справа.
                </p>
                <CodeBlock
                  title="Пример содержимого виртуального списка AdsAndCustom"
                  language="text"
                  code={`# @section Внешние блоклисты
https://raw.githubusercontent.com/hagezi/dns-blocklists/main/wildcard/pro.mini-onlydomains.txt
https://small.oisd.nl/domainswild2

# @section Включение другого локального списка
@list:corporate-telemetry

# @section Ручные правила (свои домены)
ads.example.net
metrics.internal.lan`}
                />
              </div>

              <div className="rounded border border-[#2b2b2b] bg-[#181818] p-4 text-xs leading-relaxed text-zinc-300 space-y-2">
                <h3 className="font-semibold text-white">Подключение фильтрации и блокировки в графе</h3>
                <p className="text-zinc-400">
                  В графе нода <span className="text-white">Domain List Filter</span> только маршрутизирует и не генерирует ответ сама:
                </p>
                <div className="rounded border border-[#2f2f2f] bg-[#141414] p-3 font-mono text-[11px] text-zinc-200">
                  <div>Domain List Filter (ListName = &quot;AdsAndCustom&quot;)</div>
                  <div className="pl-4 text-rose-400">├─ OnMatch  ➔ Synthetic DNS Response (Mode = NxDomain, ContinueToNext = false)</div>
                  <div className="pl-4 text-emerald-400">└─ Fallback ➔ DNS Cache (FusionCache) ➔ Multi-Upstream Resolver</div>
                </div>
              </div>

              <div className="rounded border border-[#2b2b2b] bg-[#181818] p-4 text-xs leading-relaxed text-zinc-300 space-y-2.5">
                <h3 className="font-semibold text-white">Клиенты (DoH токены и DoT/DoQ SNI-алиасы)</h3>
                <ul className="list-disc space-y-1 pl-5 text-zinc-400">
                  <li>В разделе <span className="text-white">Clients</span> заведи клиента, например <code className="text-zinc-200">laptop</code> с токеном/алиасом <code className="text-zinc-200">laptop</code>.</li>
                  <li>По <span className="text-zinc-200">DoH</span> он стучится на <code className="text-zinc-200">https://dns.example.com/laptop/dns-query</code>.</li>
                  <li>По <span className="text-zinc-200">DoT / DoQ</span> — через поддомен-алиас <code className="text-zinc-200">laptop.dns.example.com</code> (нужен wildcard-сертификат <code className="text-zinc-200">*.dns.example.com</code>).</li>
                  <li>В начале графа поставь <span className="text-white">Identify DNS Client</span> ➔ <span className="text-white">Check DNS Client</span>: авторизованных отправляй по <code className="text-emerald-400">OnMatch</code>, а неавторизованных в <code className="text-rose-400">Fallback ➔ Refused</code>.</li>
                </ul>
              </div>
            </section>
          )}

          {activeSection === 'routing' && (
            <section className="space-y-5">
              <header className="border-b border-[#2b2b2b] pb-3">
                <h1 className="text-lg font-semibold text-white">3. Маршрутизация, SNI Proxy (`mendako_ingress`) и L4-туннели</h1>
                <p className="mt-1 text-xs text-zinc-400">
                  Разделение DNS по доменам, отдача фейковых A/AAAA/HTTPS-записей для SNI Proxy и проброс TCP/UDP трафика.
                </p>
              </header>

              <div className="rounded border border-[#2b2b2b] bg-[#181818] p-4 text-xs leading-relaxed text-zinc-300 space-y-2">
                <h3 className="font-semibold text-white">Сценарий A: Split-DNS в графе</h3>
                <p className="text-zinc-400">
                  Для корпоративных доменов (<code className="text-zinc-200">\.corp\.local$</code>) пускаем трафик через локальный резолвер <code className="text-zinc-200">10.0.0.53</code>, а весь интернет — в кэш и внешний DoT Cloudflare (<code className="text-zinc-200">1.1.1.1:853</code>):
                </p>
                <div className="rounded border border-[#2f2f2f] bg-[#141414] p-3 font-mono text-[11px] text-zinc-200">
                  <div>Route by Regex (Pattern = &quot;(^|\\.)corp\\.local$&quot;)</div>
                  <div className="pl-4 text-sky-400">├─ Next     ➔ Simple Upstream (10.0.0.53)</div>
                  <div className="pl-4 text-emerald-400">└─ Fallback ➔ DNS Cache ➔ Multi-Upstream (dot://1.1.1.1:853#one.one.one.one)</div>
                </div>
              </div>

              <div className="rounded border border-[#2b2b2b] bg-[#181818] p-4 text-xs leading-relaxed text-zinc-300 space-y-2.5">
                <h3 className="font-semibold text-white">Сценарий B: Прозрачный SNI Proxy + HTTPS (SVCB Type 65) + Tor</h3>
                <ul className="list-disc space-y-1.5 pl-5 text-zinc-400">
                  <li>
                    <span className="text-white">На стороне DNS:</span> поставь ноду <span className="text-zinc-200">Domain List Filter</span> (например, список <code className="text-zinc-200">ProxyDomains</code>) ➔ <span className="text-white">Synthetic DNS Response</span> с типом <code className="text-zinc-200">INTERFACE_A / INTERFACE_AAAA</code> (или <span className="text-zinc-200">HTTPS / SVCB Record Generator</span> для браузерного ECH / Alt-Port) — клиент получит IP твоего VPS с токеном доступа.
                  </li>
                  <li>
                    <span className="text-white">На стороне SNI Proxy:</span> Rust-движок <code className="text-zinc-200">mendako_ingress</code> слушает <code className="text-zinc-200">:80</code>, <code className="text-zinc-200">:443/tcp</code> и <code className="text-zinc-200">:443/udp (QUIC)</code> без терминации TLS и роутит по SNI/HTTP Host:
                    <ul className="mt-1 list-disc pl-5">
                      <li>Свои сайты (список или regex) ➔ локальный Nginx / Kestrel (<code className="text-zinc-200">Upstream + PROXY protocol</code>).</li>
                      <li><code className="text-zinc-200">\.onion$</code> ➔ <code className="text-zinc-200">SOCKS5</code> (<code className="text-zinc-200">127.0.0.1:9050</code> — Tor).</li>
                      <li>Остальные разрешённые домены ➔ <code className="text-zinc-200">DynamicOrigin</code> (включай <code className="text-zinc-200">RequireAuth = true</code>, чтобы не открыть публичный Open Proxy!).</li>
                    </ul>
                  </li>
                  <li>
                    <span className="text-white">Tunnels:</span> в разделе <span className="text-white">Tunnels</span> можно пробросить любые произвольные TCP/UDP порты (например, игровые сервера <code className="text-zinc-200">0.0.0.0:9339</code>) с выбором конкретного исходящего IP-интерфейса.
                  </li>
                </ul>
              </div>
            </section>
          )}

          {activeSection === 'scripts' && (
            <section className="space-y-5">
              <header className="border-b border-[#2b2b2b] pb-3">
                <h1 className="text-lg font-semibold text-white">4. Комплексные сценарии и кастомные C#-скрипты</h1>
                <p className="mt-1 text-xs text-zinc-400">
                  Скрипты компилируются через Roslyn на лету, поддерживают DI (конструктор) и могут иметь несколько выходов в графе.
                </p>
              </header>

              <div className="rounded border border-emerald-900/50 bg-emerald-950/20 p-4 text-xs leading-relaxed text-zinc-300 space-y-2">
                <h3 className="font-semibold text-emerald-300">Важно про HttpClient внутри пользовательских скриптов</h3>
                <p className="text-zinc-300">
                  Никогда не пиши <code className="rounded bg-[#141414] px-1 py-0.5 text-rose-300">using var client = new HttpClient();</code> внутри <code className="text-zinc-200">Process(...)</code> — под нагрузкой это мгновенно забьёт эфемерные порты (<code className="text-zinc-200">TIME_WAIT</code>).
                </p>
                <p className="text-zinc-400">
                  Вместо этого вызывай встроенный метод базового класса{' '}
                  <code className="rounded bg-[#141414] px-1 py-0.5 text-emerald-300">using var http = GetHttpClient();</code>{' '}
                  (под капотом использует <code className="text-zinc-200">IHttpClientFactory</code> + <code className="text-zinc-200">SocketsHttpHandler</code> с <code className="text-zinc-200">PooledConnectionLifetime = 2m</code>) — можно безопасно получать лёгкий экземпляр <code className="text-zinc-200">HttpClient</code> на каждый запрос без исчерпания сокетов и залипания DNS.
                </p>
              </div>

              <CodeBlock
                title="Пример 1 (Базовый): Сплит-маршрутизатор по подсети клиента"
                language="csharp"
                code={`[ScriptNode(
    Name = "Subnet Router",
    Category = "Routing",
    Description = "Направляет локальную подсеть в OnLocal, остальных в Next.")]
public sealed class SubnetRouterScript : DnsScript
{
    [Property(Name = "CIDR Prefix (Prefix)", Description = "Например: 192.168.")]
    public string Prefix { get; set; } = "192.168.";

    [Property(Name = "On Local", Description = "Выход для локальной подсети")]
    public DnsScript? OnLocal { get; set; }

    public override ValueTask Process(DnsContext ctx, CancellationToken ct = default)
    {
        var ip = ctx.RemoteEndpoint?.Address.ToString() ?? string.Empty;
        if (ip.StartsWith(Prefix, StringComparison.Ordinal))
        {
            return OnLocal is not null
                ? OnLocal.Process(ctx, ct)
                : ValueTask.CompletedTask;
        }

        return Next is not null
            ? Next.Process(ctx, ct)
            : ValueTask.CompletedTask;
    }
}`}
              />

              <CodeBlock
                title="Пример 2 (Продвинутый): Внешняя API-проверка с GetHttpClient() и кэшем"
                language="csharp"
                code={`using System.Collections.Concurrent;

[ScriptNode(
    Name = "HTTP Threat Check",
    Category = "Security",
    Description = "Проверяет домен через внешний HTTP API с использованием GetHttpClient().")]
public sealed class HttpThreatCheckScript(ILogger<HttpThreatCheckScript> logger) : DnsScript
{
    private readonly ConcurrentDictionary<string, bool> _verdicts = new(StringComparer.OrdinalIgnoreCase);

    [Property(Name = "Check Endpoint URL")]
    public string EndpointUrl { get; set; } = "https://security.internal.local/check?domain=";

    [Property(Name = "OnBlocked", Description = "Выход при срабатывании внешней проверки")]
    public DnsScript? OnBlocked { get; set; }

    public override async ValueTask Process(DnsContext ctx, CancellationToken ct = default)
    {
        var domain = ctx.NormalizedDomain;
        if (!_verdicts.TryGetValue(domain, out var isBlocked))
        {
            try
            {
                // Безопасный новый HttpClient из пула IHttpClientFactory (без утечки сокетов):
                using var http = GetHttpClient();
                http.Timeout = TimeSpan.FromMilliseconds(400);
                var status = await http.GetStringAsync(
                    EndpointUrl + Uri.EscapeDataString(domain), ct).ConfigureAwait(false);
                isBlocked = status.Contains("BLOCK", StringComparison.OrdinalIgnoreCase);
                if (_verdicts.Count < 10_000)
                {
                    _verdicts[domain] = isBlocked;
                }
            }
            catch (Exception ex)
            {
                logger.LogDebug(ex, "Threat check timeout/error for {Domain}", domain);
                isBlocked = false;
            }
        }

        if (isBlocked)
        {
            ctx.Verdict = FilterVerdict.Block;
            if (OnBlocked is not null)
            {
                await OnBlocked.Process(ctx, ct).ConfigureAwait(false);
            }
            else
            {
                ctx.Response = ctx.CreateResponse(ReturnCode.NxDomain);
            }
            return;
        }

        if (Next is not null)
        {
            await Next.Process(ctx, ct).ConfigureAwait(false);
        }
    }
}`}
              />

              <CodeBlock
                title="Пример 3 (Комплексный пайплайн): Полная схема с ветвлением Split & Merge"
                language="text"
                code={`DNS Enter
  └─▶ Identify DNS Client
        └─▶ Check DNS Client (Auth / Active)
              ├─ [Fallback] ──▶ Synthetic Response (REFUSED)
              └─ [OnMatch]  ──▶ Anti-Amplification (Force TCP >100B)
                                  └─▶ Split & Merge Branches (All Match / Parallel)
                                        ├─ Branch 1: Domain List Filter (Ads) ──▶ Mark Verdict (Block)
                                        ├─ Branch 2: Custom HttpThreatCheck   ──▶ (Block on API hit)
                                        ├─ [On Blocked] ──▶ Synthetic Response (NXDOMAIN)
                                        └─ [Next] ────────▶ Authoritative Zones
                                                              ├─ [Match]    ──▶ Reply directly
                                                              └─ [Fallback] ──▶ DNS Cache (L1 + FusionCache)
                                                                                  └─▶ Multi-Upstream (DoT)`}
              />
            </section>
          )}
        </div>
      </main>
    </div>
  );
}
