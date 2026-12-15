package main

import (
	"bufio"
	"encoding/json"
	"flag"
	"fmt"
	"log"
	"math"
	"net"
	"net/http"
	"os"
	"os/signal"
	"path/filepath"
	"sort"
	"strings"
	"sync"
	"sync/atomic"
	"syscall"
	"time"

	"github.com/miekg/dns"
)

var totalQueries atomic.Uint64

type queryItem struct {
	name  string
	qtype uint16
}

func loadQueries(path string) ([]queryItem, error) {
	f, err := os.Open(path)
	if err != nil {
		return nil, err
	}
	defer f.Close()

	var items []queryItem
	sc := bufio.NewScanner(f)
	for sc.Scan() {
		line := strings.TrimSpace(sc.Text())
		if line == "" || strings.HasPrefix(line, "#") {
			continue
		}
		parts := strings.Fields(line)
		qtype := dns.TypeA
		if len(parts) >= 2 {
			switch strings.ToUpper(parts[1]) {
			case "AAAA":
				qtype = dns.TypeAAAA
			case "TXT":
				qtype = dns.TypeTXT
			case "MX":
				qtype = dns.TypeMX
			}
		}
		items = append(items, queryItem{
			name:  dns.Fqdn(parts[0]),
			qtype: qtype,
		})
	}
	if err := sc.Err(); err != nil {
		return nil, err
	}
	return items, nil
}

func quantile(sorted []float64, q float64) float64 {
	if len(sorted) == 0 {
		return 0
	}
	if len(sorted) == 1 {
		return sorted[0]
	}
	pos := q * float64(len(sorted)-1)
	lo := int(math.Floor(pos))
	hi := int(math.Ceil(pos))
	if lo == hi {
		return sorted[lo]
	}
	frac := pos - float64(lo)
	return sorted[lo] + frac*(sorted[hi]-sorted[lo])
}

func runProbe(target string, queriesPath string, count int, concurrency int) {
	items, err := loadQueries(queriesPath)
	if err != nil || len(items) == 0 {
		log.Fatalf("failed to load probe queries from %s: %v", queriesPath, err)
	}
	if count <= 0 {
		count = len(items)
	}
	if concurrency <= 0 {
		concurrency = 8
	}

	var idx atomic.Uint64
	var errCount atomic.Uint64
	var mu sync.Mutex
	rtts := make([]float64, 0, count)

	var wg sync.WaitGroup
	perWorker := count / concurrency
	rem := count % concurrency
	startAll := time.Now()

	for w := 0; w < concurrency; w++ {
		n := perWorker
		if w < rem {
			n++
		}
		wg.Add(1)
		go func(quota int) {
			defer wg.Done()
			client := &dns.Client{Net: "udp", Timeout: 2 * time.Second}
			local := make([]float64, 0, quota)
			for i := 0; i < quota; i++ {
				k := idx.Add(1) - 1
				q := items[int(k)%len(items)]
				m := new(dns.Msg)
				m.SetQuestion(q.name, q.qtype)
				m.RecursionDesired = true

				t0 := time.Now()
				_, _, err := client.Exchange(m, target)
				elapsedMs := float64(time.Since(t0).Nanoseconds()) / 1e6
				if err != nil {
					errCount.Add(1)
					continue
				}
				local = append(local, elapsedMs)
			}
			mu.Lock()
			rtts = append(rtts, local...)
			mu.Unlock()
		}(n)
	}
	wg.Wait()
	wallSecs := math.Max(0.001, time.Since(startAll).Seconds())

	sort.Float64s(rtts)
	var sum float64
	for _, v := range rtts {
		sum += v
	}
	mean := 0.0
	std := 0.0
	if len(rtts) > 0 {
		mean = sum / float64(len(rtts))
		var sq float64
		for _, v := range rtts {
			d := v - mean
			sq += d * d
		}
		std = math.Sqrt(sq / float64(len(rtts)))
	}

	round4 := func(v float64) float64 { return math.Round(v*10000) / 10000 }
	out := map[string]any{
		"samples":  len(rtts),
		"errors":   errCount.Load(),
		"qps":      math.Round((float64(len(rtts))/wallSecs)*100) / 100,
		"min_ms":   round4(quantile(rtts, 0.0)),
		"mean_ms":  round4(mean),
		"std_ms":   round4(std),
		"p10_ms":   round4(quantile(rtts, 0.10)),
		"p25_ms":   round4(quantile(rtts, 0.25)),
		"p50_ms":   round4(quantile(rtts, 0.50)),
		"p75_ms":   round4(quantile(rtts, 0.75)),
		"p90_ms":   round4(quantile(rtts, 0.90)),
		"p95_ms":   round4(quantile(rtts, 0.95)),
		"p99_ms":   round4(quantile(rtts, 0.99)),
		"p999_ms":  round4(quantile(rtts, 0.999)),
		"max_ms":   round4(quantile(rtts, 1.0)),
	}
	enc := json.NewEncoder(os.Stdout)
	_ = enc.Encode(out)
}

func main() {
	probeMode := flag.Bool("probe", false, "Run sub-millisecond UDP DNS latency probe and print JSON")
	probeTarget := flag.String("target", "127.0.0.1:53", "Probe target host:port")
	probeQueries := flag.String("queries", "", "Query file for probe mode")
	probeCount := flag.Int("count", 5000, "Number of probe queries")
	probeConcurrency := flag.Int("concurrency", 16, "Concurrent probe workers")

	dnsAddr := flag.String("dns-addr", "127.0.0.1:20053", "UDP/TCP listen address")
	httpAddr := flag.String("http-addr", "127.0.0.1:20080", "HTTP blocklist & stats address")
	delayMs := flag.Int("delay-ms", 0, "Artificial upstream delay in milliseconds")
	datasetsDir := flag.String("datasets-dir", "./datasets", "Directory containing blocklist files")
	flag.Parse()

	if *probeMode {
		runProbe(*probeTarget, *probeQueries, *probeCount, *probeConcurrency)
		return
	}

	delay := time.Duration(*delayMs) * time.Millisecond
	staticA := net.ParseIP("93.184.216.34").To4()
	staticAAAA := net.ParseIP("2606:2800:220:1:248:1893:25c8:1946").To16()

	mux := dns.NewServeMux()
	mux.HandleFunc(".", func(w dns.ResponseWriter, r *dns.Msg) {
		totalQueries.Add(1)
		if delay > 0 {
			time.Sleep(delay)
		}

		m := new(dns.Msg)
		m.SetReply(r)
		m.Authoritative = false
		m.RecursionAvailable = true

		for _, q := range r.Question {
			switch q.Qtype {
			case dns.TypeA:
				m.Answer = append(m.Answer, &dns.A{
					Hdr: dns.RR_Header{Name: q.Name, Rrtype: dns.TypeA, Class: dns.ClassINET, Ttl: 300},
					A:   staticA,
				})
			case dns.TypeAAAA:
				m.Answer = append(m.Answer, &dns.AAAA{
					Hdr:  dns.RR_Header{Name: q.Name, Rrtype: dns.TypeAAAA, Class: dns.ClassINET, Ttl: 300},
					AAAA: staticAAAA,
				})
			case dns.TypeTXT:
				m.Answer = append(m.Answer, &dns.TXT{
					Hdr: dns.RR_Header{Name: q.Name, Rrtype: dns.TypeTXT, Class: dns.ClassINET, Ttl: 300},
					Txt: []string{"mendako-bench"},
				})
			}
		}

		_ = w.WriteMsg(m)
	})

	udpServer := &dns.Server{Addr: *dnsAddr, Net: "udp", Handler: mux, ReusePort: true}
	tcpServer := &dns.Server{Addr: *dnsAddr, Net: "tcp", Handler: mux, ReusePort: true}

	go func() {
		if err := udpServer.ListenAndServe(); err != nil {
			log.Fatalf("UDP upstream error: %v", err)
		}
	}()
	go func() {
		if err := tcpServer.ListenAndServe(); err != nil {
			log.Fatalf("TCP upstream error: %v", err)
		}
	}()

	httpMux := http.NewServeMux()
	httpMux.HandleFunc("/health", func(w http.ResponseWriter, _ *http.Request) {
		_, _ = w.Write([]byte("ok"))
	})
	httpMux.HandleFunc("/stats", func(w http.ResponseWriter, _ *http.Request) {
		w.Header().Set("Content-Type", "application/json")
		_ = json.NewEncoder(w).Encode(map[string]any{
			"upstream_queries": totalQueries.Load(),
		})
	})
	httpMux.HandleFunc("/stats/reset", func(w http.ResponseWriter, _ *http.Request) {
		totalQueries.Store(0)
		_, _ = w.Write([]byte("reset"))
	})
	httpMux.HandleFunc("/blocklist.txt", func(w http.ResponseWriter, r *http.Request) {
		http.ServeFile(w, r, filepath.Join(*datasetsDir, "blocklist.txt"))
	})
	httpMux.HandleFunc("/blocklist_adblock.txt", func(w http.ResponseWriter, r *http.Request) {
		http.ServeFile(w, r, filepath.Join(*datasetsDir, "blocklist_adblock.txt"))
	})

	httpServer := &http.Server{Addr: *httpAddr, Handler: httpMux}
	go func() {
		if err := httpServer.ListenAndServe(); err != nil && err != http.ErrServerClosed {
			log.Fatalf("HTTP server error: %v", err)
		}
	}()

	fmt.Printf("mock-upstream listening on DNS %s (UDP/TCP) & HTTP %s\n", *dnsAddr, *httpAddr)

	sigCh := make(chan os.Signal, 1)
	signal.Notify(sigCh, syscall.SIGINT, syscall.SIGTERM)
	<-sigCh

	_ = udpServer.Shutdown()
	_ = tcpServer.Shutdown()
	_ = httpServer.Close()
}
