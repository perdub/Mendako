// curl -> Mendako (trusted MITM CA) -> TLS 1.3 + ECH -> HTTP/2 origin.
// Both TLS endpoints and the HTTPS RR authority are local to the test.
#[tokio::test]
#[ignore = "Requires CURL_ECH_BIN with HTTP/2 support"]
async fn http2_mitm_with_real_curl_and_origin_ech() {
    use crate::config::MinTlsVersion;
    use crate::ech::{base64_decode, build_ech_server_keys, generate_ech_key};
    use crate::rules::ProxyRuleConfig;
    use rama::http::server::HttpServer;
    use rama::tls::boring::core::ssl::SslCurve;

    let key = generate_ech_key("public.test", 10).unwrap();
    let keys = build_ech_server_keys(
        &base64_decode(&key.ech_config_base64).unwrap(),
        &base64_decode(&key.private_key_base64).unwrap(),
    ).unwrap();
    let config_list = base64_decode(&key.ech_config_list_base64).unwrap();
    let (resolver, dns_task) = crate::resolver::ech_test_server("h2.inner.test".into(), config_list).await;

    let (cert, pkey) = make_origin_pem("h2.inner.test");
    let cert = X509::from_pem(cert.as_bytes()).unwrap();
    let trust = cert.to_der().unwrap();
    let mut origin = SslAcceptor::mozilla_intermediate_v5(SslMethod::tls_server()).unwrap();
    origin.set_certificate(&cert).unwrap();
    origin.set_private_key(&PKey::private_key_from_pem(pkey.as_bytes()).unwrap()).unwrap();
    origin.set_min_proto_version(Some(SslVersion::TLS1_3)).unwrap();
    origin.set_curves(&[SslCurve::X25519_MLKEM768, SslCurve::X25519]).unwrap();
    origin.set_alpn_select_callback(|_, offered| {
        rama::tls::boring::core::ssl::select_next_proto(b"\x02h2", offered)
            .ok_or(rama::tls::boring::core::ssl::AlpnError::ALERT_FATAL)
    });
    let origin = origin.build();
    keys.install(origin.context()).unwrap();
    let listener = TcpListener::bind("127.0.0.1:0").await.unwrap();
    let addr = listener.local_addr().unwrap();
    let origin_task = tokio::spawn(async move {
        let (tcp, _) = listener.accept().await.unwrap();
        let stream = boring_accept(&origin, tcp).await.unwrap();
        assert_eq!(stream.ssl().selected_alpn_protocol(), Some(&b"h2"[..]));
        assert_eq!(stream.ssl().curve(), Some(SslCurve::X25519_MLKEM768));
        assert!(stream.ssl().ech_accepted());
        assert_eq!(stream.ssl().servername(NameType::HOST_NAME), Some("h2.inner.test"));
        let scope = Scope::new();
        let svc = HttpServer::new_h2(scope.clone_weak()).service(rama::service::service_fn(
            |req: Request| async move {
                assert_eq!(req.version(), rama::http::Version::HTTP_2);
                assert_eq!(req.uri().path().unwrap().as_encoded_str(), "/probe");
                Ok::<_, std::convert::Infallible>(Response::new(Body::from("ORIGIN_H2_OK")))
            },
        ));
        let _ = svc.serve(ServiceInput::new(stream)).await;
    });

    let (ca, ca_key) = make_ca_pem();
    let ca_file = std::env::temp_dir().join(format!("mendako-h2-{}.pem", std::process::id()));
    std::fs::write(&ca_file, &ca).unwrap();
    let runtime = MitmRuntime::new();
    runtime.configure(&MitmConfig {
        enabled: true,
        min_tls_version: MinTlsVersion::Tls13,
        enable_post_quantum_kex: true,
        ech_client_enabled: true,
        ca_cert_pem: Some(ca),
        ca_key_pem: Some(ca_key),
        ..Default::default()
    }).unwrap();
    runtime.update_rules(CompiledRulesEngine::compile(&[ProxyRuleConfig {
        id: "h2".into(),
        name: "h2".into(),
        enabled: true,
        host_pattern: r"h2\.inner\.test$".into(),
        set_response_headers: Some(HashMap::from([("x-mendako-h2".into(), "yes".into())])),
        ..Default::default()
    }], &[]));
    let ingress = TcpListener::bind("127.0.0.1:0").await.unwrap();
    let port = ingress.local_addr().unwrap().port();
    let proxy = tokio::spawn(async move {
        let (mut client, _) = ingress.accept().await.unwrap();
        let mut prefix = vec![0; 5];
        client.read_exact(&mut prefix).await.unwrap();
        let upstream = TcpStream::connect(addr).await.unwrap();
        crate::tls_policy::TEST_ANCHOR.scope(trust, runtime.relay_to_origin(
            client, prefix, upstream, Some((&resolver, "h2.inner.test", 443)),
        )).await
    });
    let result = tokio::task::spawn_blocking(move || {
        let output = std::process::Command::new(std::env::var("CURL_ECH_BIN").unwrap())
            .args(["-q", "--noproxy", "*", "--http2", "--tlsv1.3", "-siS", "--max-time", "10",
                "--resolve", &format!("h2.inner.test:{port}:127.0.0.1"), "--cacert"])
            .arg(&ca_file).arg(format!("https://h2.inner.test:{port}/probe")).output().unwrap();
        let _ = std::fs::remove_file(ca_file);
        output
    }).await.unwrap();
    let output = String::from_utf8_lossy(&result.stdout);
    let status = tokio::time::timeout(Duration::from_secs(3), proxy).await;
    assert!(result.status.success(), "curl: {} relay: {status:?}", String::from_utf8_lossy(&result.stderr));
    assert!(output.contains("HTTP/2 200"), "{output}");
    assert!(output.to_lowercase().contains("x-mendako-h2: yes"), "{output}");
    assert!(output.contains("ORIGIN_H2_OK"), "{output}");
    tokio::time::timeout(Duration::from_secs(2), dns_task).await.unwrap().unwrap();
    tokio::time::timeout(Duration::from_secs(3), origin_task).await.unwrap().unwrap();
}
