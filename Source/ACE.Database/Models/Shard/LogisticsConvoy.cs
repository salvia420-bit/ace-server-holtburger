using System;

namespace ACE.Database.Models.Shard;

public partial class LogisticsConvoy
{
    public ulong ConvoyId { get; set; }

    public uint OwnerMonarchId { get; set; }

    public uint VehicleGuid { get; set; }

    public string VehicleKind { get; set; } = "Semi379";

    public byte VehicleClass { get; set; } = 3;

    public string LodState { get; set; } = "Macro";

    public uint OriginTownId { get; set; }

    public uint DestTownId { get; set; }

    public uint OriginPortId { get; set; }

    public uint DestPortId { get; set; }

    public uint OriginLandblockId { get; set; }

    public uint ContainerKind { get; set; }

    public string CommodityId { get; set; } = "";

    public int CommodityQty { get; set; }

    public double SplineSM { get; set; }

    public double FuelLiters { get; set; }

    public double WorldX { get; set; }

    public double WorldY { get; set; }

    public double WorldZ { get; set; }

    public double HeadingRad { get; set; }

    public string Status { get; set; } = "EnRoute";

    public DateTime UpdatedUtc { get; set; }
}
