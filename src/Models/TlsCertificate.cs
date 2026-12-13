namespace Mendako.Models
{
    public class TlsCertificate : Item
    {
        public string Domain { get; set; } = string.Empty;

        public string Pem { get; set; } = string.Empty;

        public string Format { get; set; } = "pem";

        public DateTime IssuedAtUtc { get; set; } = DateTime.UtcNow;

        public DateTime ExpiresAtUtc { get; set; } = DateTime.UtcNow;

        public string ChallengeType { get; set; } = "self-signed";

        public string Environment { get; set; } = "self-signed";

        public bool AutoRenew { get; set; }
    }
}
