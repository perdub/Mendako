namespace Mendako.Dns.Filtering
{
    public enum DomainFilterMode
    {
        Block = 0,
        Allow = 1,
    }

    public readonly record struct DomainPattern(string Domain, bool MatchSubdomains);

    public interface IDomainMatcher
    {
        bool IsMatch(ReadOnlySpan<char> domain);
    }
}
