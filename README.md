# mendako

a modular dns server, node-graph pipeline editor, and rust sni proxy / tunnel thing i built so i don't have to glue nginx + unbound + adguard + random bash scripts together anymore.

it runs as one container.

## what's inside (the short version)

- **dns pipeline graph** — drag nodes around, wire up caching, routing, filters, upstreams, recursive resolver, subnet rate limiting, switches, and custom c# nodes. versioned snapshots compressed in sqlite so the db doesn't explode.
- **all the dns transports** — plain udp/tcp (53), dot (853), doq (853), doh (`/dns-query` + json api). dual-stack `[::]` out of the box.
- **virtual domain & ip lists** — one unified text box for both. external urls (downloaded in parallel), `@OtherList` includes, `!` exceptions, `# comments`. domains use a flat trie (with subdomains matching on by default), ips support single v4/v6, cidr, and `start-end` ranges compiled into merged intervals.
- **geoip + spamhaus** — pulls a slimmed down merged-ip mmdb + spamhaus drop (v4 & v6), checks updates by etag/sha256. filter by country, city, asn, org, vpn/proxy/tor/hosting flags, or spamhaus.
- **authoritative dns zones** — dynamic `InterfaceA` / `InterfaceAAAA` records that track host nics, `TXT` with utf-8, `SVCB`, wildcard records, all that stuff.
- **custom c# scripts & cron jobs** — write `DnsScript` nodes straight in the browser with roslyn autocomplete, or `ScheduledScript` jobs on a 5-field cron schedule. scripts get `GetHttpClient()`, `ListManager`, `IpLists`, and `IpIntel` (with `ReplaceAllAsync` when you want to swap a whole list atomically).
- **rust sni proxy + raw tunnels (`mendako_ingress`)** — sits in front of kestrel on 80/443. dynamic sni proxying, upstream forwarding, socks5 targets, raw tcp/udp tunnels (e.g. port 9339 for games), 3-tier client auth (ipv6 hmac, dns whitelist, alt-port).
- **auto let's encrypt certs** — http-01 for public ipv4/ipv6 (combined or per-ip fallback) and dns-01 for wildcards via the built-in auth zone. automatically appends the `ISRG Root X2` cross-signed by `ISRG Root X1` cert and sends the full chain on port 853 so older android private dns doesn't cry about it.
- **logs & ui** — live dns query log, sni connections log, system logs, dark ui, custom accent colors, pwa support, and a `/wiki` with actual docs for all nodes and script apis.

## running with docker compose

### recommended (host network + ipv6 anyip / ndppd)

if you want real client ips without docker nat weirdness, raw tunnels on arbitrary ports, or automatic ipv6 `/64` anyip + `ndppd` setup for sni proxy, use `network_mode: host`:

```yaml
services:
  mendako:
    image: ghcr.io/perdub/mendako:latest-dev
    pull_policy: always
    network_mode: host
    cap_add:
      - NET_ADMIN
      - NET_RAW
    volumes:
      - mendako_keys:/home/mendako/.aspnet/DataProtection-Keys
      - mendako_data:/data
    restart: unless-stopped

volumes:
  mendako_keys:
  mendako_data:
```

then just:

```bash
docker compose up -d
```

> note: if you run `network_mode: host` with `NET_ADMIN`/`NET_RAW`, mendako automatically runs `ip -6 route replace local <prefix> dev lo` and starts `ndppd` when you set an `IPv6 Prefix (/64)` in **sni proxy → listeners**. if you had a host `ndppd` service running before, disable it (`sudo systemctl disable --now ndppd`) so they don't fight.

### bridge mode (if you don't want host networking)

```yaml
services:
  mendako:
    image: ghcr.io/perdub/mendako:latest-dev
    pull_policy: always
    ports:
      - "53:53/udp"
      - "53:53/tcp"
      - "80:80/tcp"
      - "443:443/tcp"
      - "443:443/udp"
      - "853:853/tcp"
      - "853:853/udp"
      # add extra ports if you make raw tunnels, e.g.:
      # - "9339:9339/tcp"
      # - "9339:9339/udp"
    volumes:
      - mendako_keys:/home/mendako/.aspnet/DataProtection-Keys
      - mendako_data:/data
    restart: unless-stopped

volumes:
  mendako_keys:
  mendako_data:
```

## first run

1. open `https://<your-ip-or-domain>/` (you'll get redirected to `/init` if no password is set yet).
2. set your admin password.
3. pick listen address (`::` for dual-stack) and which transports you want (plain 53, dot, doq, doh).
4. enter your domain, pick the nic binding (`auto` / `public` / specific interface), copy the ns/a/aaaa records to your registrar, and let it create the authoritative zone + issue your let's encrypt certs (tries combined san first, falls back to individual orders if something gets rate-limited).
5. done. `/init` locks itself on the backend after setup, so you'll hit `/singup` when logged out and `/main` when logged in.

## quick notes

- **what's in `/data`**: sqlite db, `certificate-secret` (encrypts stored tls keys), compiled script dlls (`assemblies/`), cached external lists (`domain-lists/`, `ip-lists/`), `geoip/`, and `spamhaus/`.
- **factory reset**: wipes the entire contents of `/data` (not the mount point itself) and restarts straight back to `/init`.
- **brawl stars / game ports**: sni proxy only handles tls on 443. for raw tcp/udp ports like `9339`, add a tunnel in **ingress → tunnels** (`Both`, `[::]:9339` → `game.brawlstarsgame.com:9339`).
- **sni proxy defaults**: keep `Empty SNI Action` and `Default Policy` on `kestrel` so your admin ui and doh keep working, then add rules for the domain lists you actually want proxied.
- **android dot**: full chain (including `ISRG Root X2` signed by `ISRG Root X1`) is served automatically on port 853.
- **new relic apm (optional)**: the `newrelic-dotnet-agent` package is preinstalled in the image and stays disabled until you pass `NEW_RELIC_LICENSE_KEY` (put it in a local `.env` file alongside `docker-compose.yml`, see `.env.example`, never commit secrets to git). `docker-entrypoint.sh` enables `CORECLR_ENABLE_PROFILING=1` automatically when the key is set.
- **building from source**: just `docker build -t mendako .` (builds the react frontend, rust `libmendako_ingress.so`, and .net 11 backend in one multi-stage dockerfile).
