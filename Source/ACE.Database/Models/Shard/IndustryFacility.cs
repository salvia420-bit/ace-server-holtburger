using System;

namespace ACE.Database.Models.Shard;

public partial class IndustryFacility
{
    public uint FacilityGuid { get; set; }

    public uint Wcid { get; set; }

    public uint OwnerMonarchId { get; set; }

    public uint TownId { get; set; }

    public ulong DepositId { get; set; }

    public string ActiveRecipeId { get; set; } = "";

    public float PowerKw { get; set; }

    public DateTime UpdatedUtc { get; set; }
}
