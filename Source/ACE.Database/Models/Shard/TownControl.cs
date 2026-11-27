using System;
using System.Collections.Generic;

namespace ACE.Database.Models.Shard;

public partial class TownControl
{
    public uint TownId { get; set; }

    public string Continent { get; set; } = null!;

    public string Name { get; set; } = null!;

    public uint AnchorLandblock { get; set; }

    public string State { get; set; } = "UNCLAIMED_COLD";

    public uint OwnerMonarchId { get; set; }

    public uint AttackerMonarchId { get; set; }

    public int HoldElapsedSec { get; set; }

    public int SupplyMeterSec { get; set; }

    public int StarvingSec { get; set; }

    public long TreasuryPyreals { get; set; }

    public long EscrowPyreals { get; set; }

    public long ClearinghouseReservePyreals { get; set; }

    public float TariffBuyMul { get; set; } = 1.0f;

    public float TariffSellMul { get; set; } = 1.0f;

    public DateTime? LastDeliveryUtc { get; set; }

    public DateTime? CooldownUntilUtc { get; set; }

    public DateTime UpdatedUtc { get; set; }

    public virtual ICollection<TownVendorLedger> TownVendorLedgers { get; set; } = new List<TownVendorLedger>();

    public virtual ICollection<TownWarehouseStock> TownWarehouseStocks { get; set; } = new List<TownWarehouseStock>();

    public virtual ICollection<MonarchOrder> MonarchOrders { get; set; } = new List<MonarchOrder>();
}
