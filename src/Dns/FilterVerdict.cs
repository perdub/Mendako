namespace Mendako.Dns
{
    public enum FilterAction
    {
        None = 0,
        Blocked = 1,
        Allowed = 2,
    }

    public struct FilterVerdict
    {
        public bool IsBlocked { get; set; }

        public bool IsAllowed { get; set; }

        public readonly bool EffectiveBlocked => IsBlocked && !IsAllowed;

        public readonly FilterAction Action => EffectiveBlocked
            ? FilterAction.Blocked
            : IsAllowed
                ? FilterAction.Allowed
                : FilterAction.None;
    }
}
