using System;

namespace ACE.Database.Models.Shard;

public partial class MonarchOrder
{
    public ulong OrderId { get; set; }

    public uint MonarchId { get; set; }

    public uint TownId { get; set; }

    public string OrderType { get; set; } = "ProcurementBounty";

    public uint ItemWcid { get; set; }

    public string CommodityId { get; set; } = "";

    public int TargetQty { get; set; }

    public int RemainingQty { get; set; }

    public long RewardPyreals { get; set; }

    public uint ClaimedByGuid { get; set; }

    public string Status { get; set; } = "Open";

    public DateTime CreatedUtc { get; set; } = DateTime.UtcNow;

    public DateTime UpdatedUtc { get; set; } = DateTime.UtcNow;

    public virtual TownControl Town { get; set; } = null!;
}
