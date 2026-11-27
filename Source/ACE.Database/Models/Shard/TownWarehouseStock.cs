using System;

namespace ACE.Database.Models.Shard;

public partial class TownWarehouseStock
{
    public uint TownId { get; set; }

    public string CommodityId { get; set; } = null!;

    public int GradeBps { get; set; } = 10000;

    public int Qty { get; set; }

    public float FreshnessPct { get; set; } = 100.0f;

    public bool PoweredReefer { get; set; }

    public virtual TownControl Town { get; set; } = null!;
}
