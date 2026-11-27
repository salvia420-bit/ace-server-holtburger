using System;

namespace ACE.Database.Models.Shard;

public partial class SubsurfaceDeposit
{
    public ulong DepositId { get; set; }

    public string BasinId { get; set; } = null!;

    public uint LandblockId { get; set; }

    public float DepthM { get; set; }

    public string ResourceType { get; set; } = null!;

    public int GradeBps { get; set; } = 5000;

    public float ApiGravity { get; set; }

    public int SulfurBps { get; set; }

    public float RemainingTonnes { get; set; }

    public bool CoredFlag { get; set; }

    public DateTime UpdatedUtc { get; set; }
}
