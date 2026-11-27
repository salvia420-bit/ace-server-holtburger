using System;

namespace ACE.Database.Models.Shard;

public partial class TownVendorLedger
{
    public uint TownId { get; set; }

    public uint VendorGuid { get; set; }

    public uint ItemWcid { get; set; }

    public int StockQty { get; set; }

    public long TillPyreals { get; set; }

    public long TillCapPyreals { get; set; }

    public int? UnitPriceOverride { get; set; }

    public virtual TownControl Town { get; set; } = null!;
}
