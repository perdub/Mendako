using Mendako.Dns;
using Mendako.Scripts.Attributes;
using Mendako.Scripts.Interfaces;

namespace Mendako.Scripts.Default.Dns
{
    public enum SwitchPosition
    {
        BranchA = 0,
        BranchB = 1,
        BranchC = 2,
        Bypass = 3,
    }

    /// <summary>
    /// Manual 4-position selector switch that routes queries to the currently active output branch
    /// (<see cref="BranchA"/>, <see cref="BranchB"/>, <see cref="BranchC"/>, or <see cref="Script.Next"/> for <see cref="SwitchPosition.Bypass"/>)
    /// and supports lock-free live switching from the pipeline canvas.
    /// </summary>
    [ScriptNode(
        Name = "Manual Switch",
        Category = "Routing",
        Description = "Manual 4-position selector switch (Branch A, B, C, or Bypass -> Next). Flip outputs live directly from the pipeline canvas or inspector.")]
    public sealed class DnsSwitch : DnsScript
    {
        private volatile int _activeBranch = (int)SwitchPosition.BranchA;

        [Property(
            Name = "Active Branch",
            Description = "Currently active output position routed by this switch.",
            ShowOnNode = true,
            Live = true)]
        public SwitchPosition ActiveBranch
        {
            get => (SwitchPosition)Volatile.Read(ref _activeBranch);
            set => Volatile.Write(ref _activeBranch, (int)value);
        }

        [Property(Name = "Branch A Label", Description = "Compact label displayed on the canvas switch button for Branch A.")]
        public string BranchALabel { get; set; } = "A";

        [Property(Name = "Branch B Label", Description = "Compact label displayed on the canvas switch button for Branch B.")]
        public string BranchBLabel { get; set; } = "B";

        [Property(Name = "Branch C Label", Description = "Compact label displayed on the canvas switch button for Branch C.")]
        public string BranchCLabel { get; set; } = "C";

        [Property(Name = "Fallback To Next", Description = "If the selected branch is not connected, invoke Next instead of stopping.")]
        public bool FallbackToNext { get; set; } = true;

        [Property(Name = "Branch A", Description = "Target branch invoked when Active Branch is BranchA.")]
        public DnsScript? BranchA { get; set; }

        [Property(Name = "Branch B", Description = "Target branch invoked when Active Branch is BranchB.")]
        public DnsScript? BranchB { get; set; }

        [Property(Name = "Branch C", Description = "Target branch invoked when Active Branch is BranchC.")]
        public DnsScript? BranchC { get; set; }

        public override ValueTask Process(DnsContext dnsContext, CancellationToken cancellationToken = default)
        {
            var fallback = FallbackToNext ? Next : null;
            var target = ActiveBranch switch
            {
                SwitchPosition.BranchA => BranchA ?? fallback,
                SwitchPosition.BranchB => BranchB ?? fallback,
                SwitchPosition.BranchC => BranchC ?? fallback,
                SwitchPosition.Bypass => Next,
                _ => Next,
            };

            if (target is null)
            {
                return ValueTask.CompletedTask;
            }

            return target.Process(dnsContext, cancellationToken);
        }
    }
}
