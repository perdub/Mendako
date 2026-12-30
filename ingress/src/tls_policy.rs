use rama::{
    error::BoxError,
    extensions::Extensions,
    net::{address::HostWithPort, client::ConnectorTarget, tls::TargetEchConfig},
    tls::{
        ProtocolVersion, SupportedGroup,
        boring::client::BoringClientConfigExt,
        client::{ClientHello, EchRequirement, TlsClientConfig, TlsEncryptedClientHello},
    },
};

use crate::config::{MinTlsVersion, MitmConfig};

#[derive(Clone, Copy, PartialEq, Eq)]
pub(crate) struct TlsPolicy {
    pub min: MinTlsVersion,
    pub hybrid: bool,
    pub ech: bool,
}

impl From<&MitmConfig> for TlsPolicy {
    fn from(cfg: &MitmConfig) -> Self {
        Self {
            min: cfg.min_tls_version,
            hybrid: cfg.enable_post_quantum_kex,
            ech: cfg.ech_client_enabled,
        }
    }
}

impl TlsPolicy {
    pub fn groups(self) -> Vec<SupportedGroup> {
        let mut groups = vec![SupportedGroup::X25519, SupportedGroup::SECP256R1, SupportedGroup::SECP384R1];
        if self.hybrid {
            groups.insert(0, SupportedGroup::X25519MLKEM768);
        }
        groups
    }

    pub fn configure_groups(self, cfg: &mut TlsClientConfig) {
        cfg.set_supported_groups(self.groups());
        let mut shares = vec![SupportedGroup::X25519];
        if self.hybrid {
            shares.insert(0, SupportedGroup::X25519MLKEM768);
        }
        cfg.set_key_shares(shares);
    }

    pub fn tcp(self, hello: &ClientHello, ech: bool) -> Result<TlsClientConfig, BoxError> {
        use ProtocolVersion::{TLSv1_2, TLSv1_3};
        let legacy = [hello.protocol_version()];
        let offered = hello.supported_versions().unwrap_or(&legacy);
        let mut versions = Vec::new();
        if offered.contains(&TLSv1_3) {
            versions.push(TLSv1_3);
        }
        if !ech && self.min == MinTlsVersion::Tls12 && offered.contains(&TLSv1_2) {
            versions.push(TLSv1_2);
        }
        if versions.is_empty() {
            return Err(BoxError::from("No TLS version allowed by ingress policy"));
        }
        let mut cfg = TlsClientConfig::new()
            .with_server_verify(rama::tls::client::ServerVerifyMode::Auto)
            .with_supported_versions(versions)
            .with_encrypted_client_hello(ech)
            .with_store_server_cert_chain(true);
        if let Some(alpn) = hello.ext_alpn() {
            cfg.set_alpn(alpn.iter().cloned().collect());
        }
        if let Some(name) = hello.ext_server_name() {
            cfg.set_server_name(name.clone());
        } else {
            return Err(BoxError::from("A verified upstream TLS connection requires SNI"));
        }
        self.configure_groups(&mut cfg);
        #[cfg(test)]
        if let Ok(der) = TEST_ANCHOR.try_with(Clone::clone) {
            return Ok(cfg.try_with_server_trust_anchors(vec![der.into()])?);
        }
        Ok(cfg)
    }
}

pub(crate) fn require_ech(ext: &Extensions, target: HostWithPort, bytes: Vec<u8>) {
    ext.insert(ConnectorTarget::Authority(target.clone()));
    ext.insert(TargetEchConfig::new(target, bytes));
    ext.insert(TlsEncryptedClientHello(true));
    ext.insert(EchRequirement::Required);
}

#[cfg(test)]
tokio::task_local! { pub static TEST_ANCHOR: Vec<u8>; }

#[cfg(test)]
mod tests {
    use super::*;
    use rama::tls::client::ClientHelloExtension;

    #[test]
    fn rejects_tls12_when_minimum_is_tls13_and_disables_hybrid_groups() {
        let hello = ClientHello::new(ProtocolVersion::TLSv1_2, vec![], vec![], vec![
            ClientHelloExtension::ServerName(Some("test.example".parse().unwrap())),
        ]);
        let mut policy = TlsPolicy::from(&MitmConfig::default());
        assert!(policy.tcp(&hello, false).is_ok());
        assert!(policy.tcp(&hello, true).is_err());
        policy.min = MinTlsVersion::Tls13;
        assert!(policy.tcp(&hello, false).is_err());
        assert!(policy.groups().contains(&SupportedGroup::X25519MLKEM768));
        policy.hybrid = false;
        assert!(!policy.groups().contains(&SupportedGroup::X25519MLKEM768));
    }
}
