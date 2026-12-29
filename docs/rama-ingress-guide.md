# Mendako Rama Ingress Guide

Единая нативная библиотека **`libmendako_ingress.so`** (`cdylib`, загружается в .NET через `[LibraryImport]`). На Linux все внутренние символы BoringSSL/Rust скрыты (`-Wl,--exclude-libs,ALL`, `--version-script=ingress/exports.map`), экспортируются строго функции `edge_*`.

## Архитектура

- **L4 Transparent SNI Proxy (`tcp_proxy.rs`, `udp_proxy.rs`)**: слушает `:80/tcp`, `:443/tcp`, `:443/udp` и `raw_forwards` (порты DoT/DoQ `:853` остаются на стороне .NET).
- **L7 TLS/HTTP MITM (`mitm.rs`)**: построен на `rama` (`TlsMitmRelay` + `HttpMitmRelay` + `RulesMiddlewareLayer` + `RotoEngine` + `DecompressionLayer`/`StreamCompressionLayer`).
- **L7 QUIC/HTTP3 MITM (`quic_mitm.rs`)**: loopback UDP-листенер (`127.0.0.1:0`) со стеком `DatagramDemux` → `QuicAdmissionLayer` → `PeekQuicClientHelloService` (`QuicMitmIngress`) → `QuicMitmRelay` → `AlpnRouter(HTTP_3, Http3MitmRelay)`. Маршруты с `mode: "terminate"` в `udp_proxy.rs` прозрачно пересылают QUIC в `QuicMitmRuntime`.
- **Динамический выпуск leaf-сертификатов (`certs.rs`)**: `Intermediate CA` хранится в RAM/БД (приватный ключ наружу не отдаётся), leaf-сертификаты подписываются на лету и кэшируются с TTL и LRU.

## Encrypted Client Hello (ECH)

1. В админке **SNI Proxy → MITM, Intermediate CA & TLS Profile**:
   - Включите **`MITM Enabled`**, выпустите/скачайте `mendako-ca.pem`.
   - В блоке **Encrypted Client Hello (ECH)** включите **`ECH Enabled`**.
   - Укажите **`ECH Public Name`** (например, `ya.ru` или свой `ech.dns.kursovaya.cv`) и **`ECH Fallback Cover Address`** (`IP:443` реального сервера прикрытия).
   - Нажмите **`Generate ECH Key`** → **`Save Settings`**.
2. **Ротация ключей (`[current, previous]`)**: при повторной генерации ключа предыдущая пара автоматически сохраняется как `previous` (`retry=false`) — клиенты со старым закэшированным `ECHConfigList` продолжают расшифровываться, а в `retry_configs` и DNS `HTTPS` RR отдаётся только новый ключ (`retry=true`).
3. **Защита от браузерного ECH GREASE**: входящие TLS-соединения с расширением `0xfe0d` перехватываются в `relay_ech_tcp` **только** когда `outer_sni` совпадает с `ech_public_name`. Обычный трафик (включая админку `dns.kursovaya.cv`) с GREASE спокойно уходит в Kestrel или свой маршрут.
4. **Cover fallback**: обычные запросы **без** ECH на `ech_public_name` прозрачно пробрасываются по L4 TCP на `ech_fallback_address` и получают настоящий сертификат сервера прикрытия.
5. **Правила и Roto**: расшифрованный ECH HTTP-поток проходит через `HttpPeekRouter` → `HttpMitmRelay` → `RulesMiddlewareLayer` + `RotoEngine` (работают заголовки, редиректы, блокировки, `strip_csp`, `inject_js`, `replace_body`, `*.internal-proxy` и Roto JIT).
6. **ALPN**: в `relay_ech_tcp` включён ALPN `["h2", "http/1.1"]`.

## Проверка через `curl-ech` (с поддержкой ECH и HTTP/3)

В стоковом Debian bookworm `curl 7.88` нет `--ech` / `HTTP/3`. Используйте статическую сборку `stunnel/static-curl` (`8.24.0+`).

### 1. Прямая проверка ECH (строгий режим + проверка CA)
```bash
curl-ech -v -i --noproxy '*' \
  --cacert mendako-ca.pem \
  --resolve example.com:443:2.26.76.191 \
  --ech "ecl:<ECH_CONFIG_LIST_BASE64>" \
  --ech hard \
  https://example.com/
```
Ожидается:
- `* ECH: result 'succeeded' (inner=example.com, outer=<ech_public_name>)`
- При использовании `-k` вместо `--cacert` OpenSSL не может проверить подпись CA, поэтому `curl` выведет `'bad name (tolerated without peer verification)'`, хотя расшифровка `inner` всё равно прошла.

### 2. Через DoH (автоматический `ech=` из `HTTPS` RR)
```bash
curl-ech -v -i --noproxy '*' \
  --cacert mendako-ca.pem \
  --doh-url https://dns.kursovaya.cv/<token>/dns-query \
  --ech hard \
  https://example.com/
```
*(Домен должен быть завёрнут на прокси в DNS-графе, а `DnsHttpsRecordNode` отдавать `HTTPS` RR с `ech=`.)*

### 3. Проверка cover fallback (без ECH)
```bash
curl-ech -v -I --noproxy '*' \
  --resolve <ech_public_name>:443:2.26.76.191 \
  https://<ech_public_name>/
```

### 4. Проверка HTTP/3 MITM
```bash
curl-ech -v -i --noproxy '*' \
  --cacert mendako-ca.pem \
  --http3-only \
  --resolve example.com:443:2.26.76.191 \
  https://example.com/
```

## Proxy Rules, JS Assets, Roto JIT и Live Connections

В левом меню выделены отдельные страницы:
- **`/proxy-rules`** — декларативные правила (`block`, `redirect`, `modify`, `inject_js`, `strip_csp`, `replace_body`).
- **`/js-assets`** — JS-файлы в RAM, доступные по `https://<slug>.internal-proxy/` или `/__mendako/js/<slug>.js`. Полноразмерный Monaco Editor + `?id=` в URL.
- **`/roto-scripts`** — JIT-скрипты `Roto` (`fn allow(url: String) -> bool`, `fn rewrite(url: String) -> String`) с горячей перекомпиляцией без падения старого скрипта при ошибке. Полноразмерный Monaco Editor + автокомплит + `?id=` в URL.
- **`/live-connections`** — список активных соединений (автообновление раз в 2 сек), принудительный `Kill` и настраиваемый шейпинг (`Bandwidth kbps`, `Latency ms`, `Jitter ±ms`, `Stall After bytes`) через `PATCH /api/ingress/connections/{connId}/degradation` (`edge_set_connection_degradation`). В TCP-потоке поддерживается реальное применение через `pump_streams_with_entry` / `apply_degradation`.

## Browser Profile

- `egress_browser_profile` (`default` / `chrome` / `firefox` / `safari`) применяется в `RulesMiddlewareService` (подстановка соответствующего `User-Agent`).

## Mirror-режим (мультиаккаунты)

- Короткая ссылка: `http://x.com.main.mirror.<suffix>/path` → `HTTP 301` на `https://x-com--main.<suffix>/path`.
- Канонический хост: `x-com--main.<suffix>` (совпадает с wildcard-сертификатом `*.<suffix>`).
- В `RulesMiddlewareService` автоматически:
  - подменяет входящий `Host` на `x.com`,
  - переписывает `Location` редиректы обратно на `https://x-com--main.<suffix>/...`,
  - вырезает `Domain=...` из `Set-Cookie` для полной изоляции cookie между профилями,
  - переписывает абсолютные ссылки `http(s)://x.com/...` внутри HTML/JSON ответов на `https://x-com--main.<suffix>/...`.

## Диагностика в `stats_snapshot`

`EdgeStatsSnapshot` теперь возвращает состояние подсистем: `mitm_ready`, `ca_loaded`, `ech_keys_loaded`, `quic_mitm_ready`, `quic_mitm_port`, `leaf_cert_cache_len`, `roto_error_count`.

## CI и тесты

Единый воркфлоу `.github/workflows/docker-publish.yml` (`CI & Docker Publish`):
- `dotnet-tests` — юнит-тесты .NET.
- `rust-check`:
  - `cargo test --all-targets` (L4/SNI/QUIC, MITM с ECDSA P-256/P-384/RSA-2048, ECH расшифровка и ротация `[current, previous]`, ECH GREASE → Kestrel, `QuicMitmRuntime::start`, Roto JIT, JS assets, mirror helpers, connection degradation).
  - `ech_proxy_with_real_curl_ech` — реальный `curl-ech 8.24.0 --ech hard --cacert` сквозь живой `EdgeEngine` (проверяет `ECH: result 'succeeded'`, заголовок `x-mendako-ech-mitm: 1`, `CURL_ECH_INNER_OK` и L4 fallback без ECH).
  - `http3_mitm_with_real_curl_h3` — реальный `curl-ech 8.24.0 --http3-only --cacert` сквозь `QuicMitmRuntime` → `Http3MitmRelay` → `RulesMiddlewareLayer` (проверяет `HTTP/3 200`, `x-mendako-h3-mitm: 1`, `H3_UPSTREAM_OK`).
  - Проверка таблицы экспортируемых символов (`nm -D`), строго `edge_*`.
- `build-and-push` — параллельная сборка образов `Release` (`opt-level=3, lto=fat`) и `Debug` (`opt-level=1, lto=thin`).
