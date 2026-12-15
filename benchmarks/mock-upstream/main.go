package main

import (
	"encoding/json"
	"flag"
	"fmt"
	"log"
	"net"
	"net/http"
	"os"
	"os/signal"
	"path/filepath"
	"sync/atomic"
	"syscall"
	"time"

	"github.com/miekg/dns"
)

var totalQueries atomic.Uint64

func main() {
	dnsAddr := flag.String("dns-addr", "127.0.0.1:20053", "UDP/TCP listen address")
	httpAddr := flag.String("http-addr", "127.0.0.1:20080", "HTTP blocklist & stats address")
	delayMs := flag.Int("delay-ms", 0, "Artificial upstream delay in milliseconds")
	datasetsDir := flag.String("datasets-dir", "./datasets", "Directory containing blocklist files")
	flag.Parse()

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
