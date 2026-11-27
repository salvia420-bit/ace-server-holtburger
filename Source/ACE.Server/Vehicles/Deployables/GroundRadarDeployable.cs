using System;
using System.Collections.Generic;
using System.Numerics;
using ACE.Entity;
using ACE.Entity.Enum.Properties;
using ACE.Entity.Models;
using ACE.Server.Managers;
using ACE.Server.Vehicles.AirDefense;
using ACE.Server.WorldObjects;

namespace ACE.Server.Vehicles.Deployables
{
    /// <summary>
    /// Ground Radar (WCID 4000015, Unified ISO 6780 Full Pallet).
    /// 600m spinning surface radar (30 RPM = 180 deg/s) tracking outdoor players and ground vehicles via IFF,
    /// with optional monster targeting. Broadcasts Vehicle_GroundContacts (0x090D).
    /// </summary>
    public class GroundRadarDeployable : DeployableBase
    {
        public const uint GroundRadarWeenieClassId = 4_000_015;
        public const float RPM = 30.0f;
        public const float DegreesPerSecond = RPM * 360.0f / 60.0f; // 180 deg/s
        public const float MaxRangeM = 600.0f;

        public float SweepAngleDeg { get; set; } = 0.0f;
        public bool TargetMonsters { get; set; } = false;
        public override float PowerWatts => (IsPacked || !IsActive || IsStowed) ? 0.0f : 500.0f;

        public uint DeployerFellowshipId { get; }
        public string DeployerMonarchName { get; }
        public GuildRadarPolicy Policy { get; set; }

        public uint EffectiveMonarchId
        {
            get
            {
                if (AffiliatedTownId != 0)
                {
                    var state = Economy.TownEconomyManager.GetTownState(AffiliatedTownId);
                    if (state != null)
                    {
                        lock (state.SyncRoot)
                        {
                            if (state.Control.OwnerMonarchId != 0)
                                return state.Control.OwnerMonarchId;
                        }
                    }
                    if (OwnerMonarchId != 0)
                        return OwnerMonarchId;
                    return 0;
                }
                return OwnerMonarchId != 0 ? OwnerMonarchId : DeployerMonarchId;
            }
        }

        public bool IsOwnershipOverridden =>
            (AffiliatedTownId != 0 || OwnerMonarchId != 0) && EffectiveMonarchId != DeployerMonarchId;

        private double _scanTimer = 0.0;
        private readonly List<GroundContactWire> _latestContacts = new List<GroundContactWire>();
        private readonly object _contactsLock = new object();

        public GroundRadarDeployable(Weenie weenie, ObjectGuid guid, Vehicle parentVehicle = null, Player deployer = null)
            : base(weenie, guid, parentVehicle, deployer)
        {
            Kind = DeployableKind.GroundRadar;
            Pallet = PalletSize.Full;
            OnlineFlags = DeployableOnlineFlags.Active;
            DeployerMonarchId = deployer != null ? Command.Handlers.TownCommands.ResolveEffectiveMonarchId(deployer) : 0u;
            DeployerFellowshipId = deployer?.Fellowship != null ? (uint)deployer.Fellowship.GetHashCode() : 0;
            DeployerMonarchName = deployer?.Allegiance?.Monarch?.Player?.Name ?? deployer?.Allegiance?.AllegianceName ?? deployer?.Name ?? string.Empty;
        }

        public void ClearContacts()
        {
            lock (_contactsLock)
                _latestContacts.Clear();
        }

        public static Weenie BuildWeenie(Vehicle parentVehicle = null, Player deployer = null)
        {
            return BuildDeployableWeenie(
                GroundRadarWeenieClassId,
                "hbdeployable_groundradar",
                "Mobile Ground-Surveillance Radar",
                "600m surface radar (30 RPM). Sweeps outdoor players, ground vehicles, and hostile contacts."
            );
        }

        public override void Tick(double elapsedSeconds)
        {
            base.Tick(elapsedSeconds);
            if (!double.IsFinite(elapsedSeconds) || elapsedSeconds <= 0.0) return;
            if (!IsPowered)
            {
                lock (_contactsLock) { _latestContacts.Clear(); }
                return;
            }

            SweepAngleDeg = (SweepAngleDeg + DegreesPerSecond * (float)elapsedSeconds) % 360.0f;
            YawRad = (float)(SweepAngleDeg * Math.PI / 180.0);

            _scanTimer += elapsedSeconds;
            if (_scanTimer >= 0.5) // 2 Hz radar scan
            {
                _scanTimer = 0.0;
                ScanContacts();
            }
        }

        public GuildRadarPolicy EffectivePolicy =>
            Policy ?? (EffectiveMonarchId != 0 ? RadarIff.GetOrCreateMonarchPolicy(EffectiveMonarchId) : null);

        public IffStanding ResolvePlayerStanding(Player target)
        {
            if (target == null) return IffStanding.Hostile;
            var effectiveMonarchId = EffectiveMonarchId;
            var ownershipOverridden = IsOwnershipOverridden;
            if (!ownershipOverridden)
            {
                var deployer = DeployerPlayerGuid != 0 ? PlayerManager.GetOnlinePlayer(DeployerPlayerGuid) : null;
                if (deployer?.Fellowship != null && target.Fellowship != null && deployer.Fellowship == target.Fellowship)
                    return IffStanding.Friendly;
            }
            var effTargetMonarch = Command.Handlers.TownCommands.ResolveEffectiveMonarchId(target);
            uint? targetMonarchId = effTargetMonarch != 0 ? effTargetMonarch : null;
            string targetMonarchName = target.Allegiance?.Monarch?.Player?.Name ?? target.Allegiance?.AllegianceName;
            uint? targetFellowshipId = target.Fellowship != null ? (uint?)target.Fellowship.GetHashCode() : null;
            return RadarIff.ResolveStanding(
                target.Guid.Full,
                targetMonarchId,
                targetMonarchName,
                targetFellowshipId,
                ownershipOverridden ? 0u : DeployerPlayerGuid,
                effectiveMonarchId != 0 ? effectiveMonarchId : null,
                ownershipOverridden ? null : (DeployerFellowshipId != 0 ? DeployerFellowshipId : null),
                EffectivePolicy);
        }

        public IffStanding ResolveVehicleStanding(Vehicle v)
        {
            if (v == null) return IffStanding.Hostile;
            uint effectiveGuid = v.Pilot;
            if (effectiveGuid == 0 && v.SeatOccupants != null)
            {
                for (int i = 0; i < v.SeatOccupants.Length; i++)
                {
                    if (v.SeatOccupants[i] != 0)
                    {
                        effectiveGuid = v.SeatOccupants[i];
                        break;
                    }
                }
            }
            if (effectiveGuid == 0)
                effectiveGuid = v.SpawnedBy;

            var policy = EffectivePolicy;
            var effectiveMonarchId = EffectiveMonarchId;
            var ownershipOverridden = IsOwnershipOverridden;

            if (effectiveGuid == 0 && v.OwnerMonarchId == 0 && string.IsNullOrWhiteSpace(v.OwnerMonarchName))
                return policy?.DefaultStanding ?? IffStanding.Hostile;

            if (effectiveGuid == 0 && (v.OwnerMonarchId != 0 || !string.IsNullOrWhiteSpace(v.OwnerMonarchName)))
            {
                return RadarIff.ResolveStanding(
                    0u,
                    v.OwnerMonarchId != 0 ? v.OwnerMonarchId : (uint?)null,
                    !string.IsNullOrWhiteSpace(v.OwnerMonarchName) ? v.OwnerMonarchName : null,
                    null,
                    ownershipOverridden ? 0u : DeployerPlayerGuid,
                    effectiveMonarchId != 0 ? effectiveMonarchId : null,
                    ownershipOverridden ? null : (DeployerFellowshipId != 0 ? DeployerFellowshipId : null),
                    policy);
            }

            if (!ownershipOverridden && effectiveGuid == DeployerPlayerGuid)
                return IffStanding.Friendly;

            var targetPlayer = PlayerManager.GetOnlinePlayer(effectiveGuid);
            if (!ownershipOverridden)
            {
                var deployer = DeployerPlayerGuid != 0 ? PlayerManager.GetOnlinePlayer(DeployerPlayerGuid) : null;
                if (deployer?.Fellowship != null && targetPlayer?.Fellowship != null && deployer.Fellowship == targetPlayer.Fellowship)
                    return IffStanding.Friendly;
            }
            var effTargetMonarch = targetPlayer != null ? Command.Handlers.TownCommands.ResolveEffectiveMonarchId(targetPlayer) : 0u;
            if (effTargetMonarch == 0 && v.OwnerMonarchId != 0)
                effTargetMonarch = v.OwnerMonarchId;
            uint? targetMonarchId = effTargetMonarch != 0 ? effTargetMonarch : null;
            string targetMonarchName = targetPlayer?.Allegiance?.Monarch?.Player?.Name ?? targetPlayer?.Allegiance?.AllegianceName ?? (!string.IsNullOrWhiteSpace(v.OwnerMonarchName) ? v.OwnerMonarchName : null);
            uint? targetFellowshipId = targetPlayer?.Fellowship != null ? (uint?)targetPlayer.Fellowship.GetHashCode() : null;
            return RadarIff.ResolveStanding(
                effectiveGuid,
                targetMonarchId,
                targetMonarchName,
                targetFellowshipId,
                ownershipOverridden ? 0u : DeployerPlayerGuid,
                effectiveMonarchId != 0 ? effectiveMonarchId : null,
                ownershipOverridden ? null : (DeployerFellowshipId != 0 ? DeployerFellowshipId : null),
                policy);
        }

        private static bool IsPlayerDeadSafe(Player player) => IsCreatureDeadSafe(player);

        private static bool IsCreatureDeadSafe(Creature creature)
        {
            if (creature == null) return true;
            try
            {
                return creature.Vitals != null
                    && creature.Vitals.ContainsKey(PropertyAttribute2nd.MaxHealth)
                    && creature.IsDead;
            }
            catch { return false; }
        }

        public int ContactCount
        {
            get
            {
                lock (_contactsLock)
                    return _latestContacts.Count;
            }
        }

        private void ScanContacts()
        {
            if (Location == null) return;
            var contacts = new List<GroundContactWire>();
            var center = GlobalPosition;

            // 1. Scan online outdoor players
            var ownershipOverridden = IsOwnershipOverridden;
            foreach (var p in PlayerManager.GetAllOnline())
            {
                if (p == null || p.Location == null) continue;
                if (!ownershipOverridden && p.Guid.Full == DeployerPlayerGuid) continue;
                if (p.Location.Indoors || IsPlayerDeadSafe(p) || p.IsLoggingOut) continue;
                var (px, py, pz) = Vehicle.ToGlobal(p.Location);
                var pPos = new Vector3((float)px, (float)py, (float)pz);
                float dist = Vector3.Distance(center, pPos);
                if (dist <= MaxRangeM)
                {
                    float heading = (float)VehicleManager.HeadingOf(p.Location.Rotation);
                    byte headingU8 = (byte)Math.Clamp(Math.Round((heading / (2.0 * Math.PI)) * 255.0), 0, 255);
                    contacts.Add(new GroundContactWire
                    {
                        TargetGuid = p.Guid.Full,
                        DxM = pPos.X - center.X,
                        DyM = pPos.Y - center.Y,
                        DzM = pPos.Z - center.Z,
                        Kind = (byte)GroundContactKind.Player,
                        Standing = (byte)ResolvePlayerStanding(p),
                        HeadingU8 = headingU8,
                        SpeedMpsU8 = 0,
                        Flags = 0,
                    });
                }
            }

            // 2. Scan active ground vehicles
            foreach (var v in VehicleManager.All)
            {
                if (v == null || v.Location == null || v.Guid.Full == ParentVehicleGuid) continue;
                if (v.IsDestroyed || v.Profile?.Locomotion != VehicleLocomotion.Ground) continue;
                var vLoc = v.VehiclePosition();
                var (vx, vy, vz) = Vehicle.ToGlobal(vLoc);
                var vPos = new Vector3((float)vx, (float)vy, (float)vz);
                float dist = Vector3.Distance(center, vPos);
                if (dist <= MaxRangeM)
                {
                    float speed = (float)Math.Abs(v.State.Speed);
                    byte speedU8 = (byte)Math.Clamp(Math.Round(speed), 0, 255);
                    float heading = (float)v.State.Heading;
                    byte headingU8 = (byte)Math.Clamp(Math.Round((heading / (2.0 * Math.PI)) * 255.0), 0, 255);
                    contacts.Add(new GroundContactWire
                    {
                        TargetGuid = v.Guid.Full,
                        DxM = vPos.X - center.X,
                        DyM = vPos.Y - center.Y,
                        DzM = vPos.Z - center.Z,
                        Kind = (byte)GroundContactKind.Vehicle,
                        Standing = (byte)ResolveVehicleStanding(v),
                        HeadingU8 = headingU8,
                        SpeedMpsU8 = speedU8,
                        Flags = 0,
                    });
                }
            }

            // 3. Scan outdoor hostile monsters if enabled (exclude players, vendors, pets, passive/non-attackable NPCs)
            if (TargetMonsters && CurrentLandblock != null)
            {
                foreach (var wo in CurrentLandblock.GetWorldObjectsForPhysicsHandling())
                {
                    if (wo is not Creature c) continue;
                    if (c is Player || c is Vendor || c is Pet || c is Cow || c is GamePiece) continue;
                    if (c.WeenieType == ACE.Entity.Enum.WeenieType.Vendor
                        || c.WeenieType == ACE.Entity.Enum.WeenieType.Pet
                        || c.WeenieType == ACE.Entity.Enum.WeenieType.CombatPet)
                        continue;
                    if (!c.Attackable || c.IsNPC || c.Tolerance.HasFlag(ACE.Entity.Enum.Tolerance.NoAttack)) continue;
                    if (c.IsDestroyed || c.Teleporting || c.Location == null || c.Location.Indoors || IsCreatureDeadSafe(c)) continue;

                    var (cx, cy, cz) = Vehicle.ToGlobal(c.Location);
                    var cPos = new Vector3((float)cx, (float)cy, (float)cz);
                    float dist = Vector3.Distance(center, cPos);
                    if (dist <= MaxRangeM)
                    {
                        contacts.Add(new GroundContactWire
                        {
                            TargetGuid = c.Guid.Full,
                            DxM = cPos.X - center.X,
                            DyM = cPos.Y - center.Y,
                            DzM = cPos.Z - center.Z,
                            Kind = (byte)GroundContactKind.Monster,
                            Standing = (byte)IffStanding.Hostile,
                            HeadingU8 = 0,
                            SpeedMpsU8 = 0,
                            Flags = 0,
                        });
                    }
                }
            }

            lock (_contactsLock)
            {
                _latestContacts.Clear();
                _latestContacts.AddRange(contacts);
            }

            // Broadcast Vehicle_GroundContacts (0x090D)
            var msg = new VehicleGroundContactsMsg
            {
                RadarGuid = Guid.Full,
                ParentVehicle = ParentVehicleGuid,
                RadarX = center.X,
                RadarY = center.Y,
                RadarZ = center.Z,
                RangeM = MaxRangeM,
                SweepAngleRad = (float)(SweepAngleDeg * Math.PI / 180.0),
                Contacts = contacts,
            };

            if (Location == null) return;
            var deployer = DeployerPlayerGuid != 0 ? PlayerManager.GetOnlinePlayer(DeployerPlayerGuid) : null;
            VehicleManager.BroadcastNear(Location, MaxRangeM, deployer, () => msg);
        }

        public bool FindNearestGroundContact(out uint targetGuid, out Vector3 targetPos, out Vector3 targetVel, float maxRange = MaxRangeM)
        {
            targetGuid = 0;
            targetPos = Vector3.Zero;
            targetVel = Vector3.Zero;

            lock (_contactsLock)
            {
                float bestDistSq = maxRange * maxRange;
                bool found = false;

                foreach (var c in _latestContacts)
                {
                    if (c.Standing != (byte)IffStanding.Hostile) continue;
                    float distSq = c.DxM * c.DxM + c.DyM * c.DyM + c.DzM * c.DzM;
                    if (distSq < bestDistSq)
                    {
                        bestDistSq = distSq;
                        targetGuid = c.TargetGuid;
                        targetPos = GlobalPosition + new Vector3(c.DxM, c.DyM, c.DzM);
                        float speed = c.SpeedMpsU8;
                        float headingRad = (float)(c.HeadingU8 / 255.0 * 2.0 * Math.PI);
                        targetVel = new Vector3((float)Math.Sin(headingRad) * speed, (float)Math.Cos(headingRad) * speed, 0f);
                        found = true;
                    }
                }
                return found;
            }
        }
    }
}
