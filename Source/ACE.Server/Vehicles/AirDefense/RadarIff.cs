using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using ACE.Server.Managers;
using ACE.Server.WorldObjects;

namespace ACE.Server.Vehicles.AirDefense
{
    /// <summary>
    /// Configurable IFF policy for monarchies and radar stations.
    /// Maps monarch IDs and guild/monarch names to IFF standings.
    /// </summary>
    public class GuildRadarPolicy
    {
        public Dictionary<uint, IffStanding> PolicyByMonarchId { get; } = new Dictionary<uint, IffStanding>();
        public Dictionary<string, IffStanding> PolicyByMonarchName { get; } = new Dictionary<string, IffStanding>(StringComparer.OrdinalIgnoreCase);

        /// <summary>Default standing for foreign / unlisted contacts (defaults to Hostile).</summary>
        public IffStanding DefaultStanding { get; set; } = IffStanding.Hostile;

        public void SetStanding(uint monarchId, IffStanding standing) => PolicyByMonarchId[monarchId] = standing;
        public void SetStanding(string monarchName, IffStanding standing) => PolicyByMonarchName[monarchName] = standing;
        public bool RemoveStanding(uint monarchId) => PolicyByMonarchId.Remove(monarchId);
        public bool RemoveStanding(string monarchName) => PolicyByMonarchName.Remove(monarchName);

        public void Clear()
        {
            PolicyByMonarchId.Clear();
            PolicyByMonarchName.Clear();
            DefaultStanding = IffStanding.Hostile;
        }

        public IffStanding GetStanding(uint monarchId) =>
            PolicyByMonarchId.TryGetValue(monarchId, out var s) ? s : DefaultStanding;

        public IffStanding GetStanding(string monarchName) =>
            (!string.IsNullOrWhiteSpace(monarchName) && PolicyByMonarchName.TryGetValue(monarchName, out var s)) ? s : DefaultStanding;
    }

    /// <summary>
    /// Feature 34: Monarch & Guild IFF Resolution Engine.
    /// </summary>
    public static class RadarIff
    {
        private static readonly ConcurrentDictionary<uint, GuildRadarPolicy> monarchPolicies = new ConcurrentDictionary<uint, GuildRadarPolicy>();

        public static GuildRadarPolicy GetOrCreateMonarchPolicy(uint monarchId) =>
            monarchPolicies.GetOrAdd(monarchId, _ => new GuildRadarPolicy());

        public static void SetMonarchPolicy(uint monarchId, GuildRadarPolicy policy) =>
            monarchPolicies[monarchId] = policy;

        public static void ResetPolicies() => monarchPolicies.Clear();

        /// <summary>
        /// Resolves IFF standing for a target vehicle relative to a deployed radar station.
        /// </summary>
        public static IffStanding ResolveStanding(Vehicle target, RadarStation station)
        {
            if (target == null || station == null)
                return IffStanding.Hostile;

            var policy = station.Policy;
            var pilotGuid = target.Pilot;
            if (pilotGuid == 0)
                return policy?.DefaultStanding ?? IffStanding.Hostile;

            if (pilotGuid == station.DeployerPlayerGuid)
                return IffStanding.Friendly;

            var targetPlayer = PlayerManager.GetOnlinePlayer(pilotGuid);
            uint? targetMonarchId = targetPlayer?.MonarchId ?? targetPlayer?.Allegiance?.MonarchId;
            string targetMonarchName = targetPlayer?.Allegiance?.Monarch?.Player?.Name ?? targetPlayer?.Allegiance?.AllegianceName;
            uint? targetFellowshipId = targetPlayer?.Fellowship != null ? (uint?)targetPlayer.Fellowship.GetHashCode() : null;

            return ResolveStanding(
                pilotGuid,
                targetMonarchId,
                targetMonarchName,
                targetFellowshipId,
                station.DeployerPlayerGuid,
                station.DeployerMonarchId != 0 ? station.DeployerMonarchId : null,
                station.DeployerFellowshipId != 0 ? station.DeployerFellowshipId : null,
                policy);
        }

        /// <summary>
        /// Resolves IFF standing between a target pilot and the radar deployer.
        /// </summary>
        public static IffStanding ResolveStanding(Player targetPilot, Player deployer, GuildRadarPolicy policy = null)
        {
            var targetPilotGuid = targetPilot?.Guid.Full ?? 0;
            var targetMonarchId = targetPilot?.MonarchId ?? targetPilot?.Allegiance?.MonarchId;
            var targetMonarchName = targetPilot?.Allegiance?.Monarch?.Player?.Name ?? targetPilot?.Allegiance?.AllegianceName;
            var targetFellowshipId = targetPilot?.Fellowship != null ? (uint?)targetPilot.Fellowship.GetHashCode() : null;

            var deployerGuid = deployer?.Guid.Full ?? 0;
            var deployerMonarchId = deployer?.MonarchId ?? deployer?.Allegiance?.MonarchId;
            var deployerFellowshipId = deployer?.Fellowship != null ? (uint?)deployer.Fellowship.GetHashCode() : null;

            // Direct fellowship reference comparison if both players online
            if (targetPilot?.Fellowship != null && deployer?.Fellowship != null && targetPilot.Fellowship == deployer.Fellowship)
                return IffStanding.Friendly;

            return ResolveStanding(
                targetPilotGuid, targetMonarchId, targetMonarchName, targetFellowshipId,
                deployerGuid, deployerMonarchId, deployerFellowshipId,
                policy);
        }

        /// <summary>
        /// Overload accepting raw values for pure unit testing and mock entities.
        /// </summary>
        public static IffStanding ResolveStanding(
            uint targetPilotGuid,
            uint? targetMonarchId,
            string targetMonarchName,
            uint? targetFellowshipId,
            uint deployerGuid,
            uint? deployerMonarchId,
            uint? deployerFellowshipId,
            GuildRadarPolicy policy = null)
        {
            // 0. Unpiloted vehicle -> DefaultStanding (Hostile)
            if (targetPilotGuid == 0)
                return policy?.DefaultStanding ?? IffStanding.Hostile;

            // 1. Deployer self -> Friendly
            if (targetPilotGuid == deployerGuid)
                return IffStanding.Friendly;

            // 2. Same monarch -> Friendly
            if (targetMonarchId.HasValue && deployerMonarchId.HasValue &&
                targetMonarchId.Value != 0 && targetMonarchId.Value == deployerMonarchId.Value)
                return IffStanding.Friendly;

            // 3. Same fellowship -> Friendly
            if (targetFellowshipId.HasValue && deployerFellowshipId.HasValue &&
                targetFellowshipId.Value != 0 && targetFellowshipId.Value == deployerFellowshipId.Value)
                return IffStanding.Friendly;

            // 4. Policy lookup by MonarchId
            if (policy != null && targetMonarchId.HasValue && policy.PolicyByMonarchId.TryGetValue(targetMonarchId.Value, out var standingById))
                return standingById;

            // 5. Policy lookup by MonarchName (case-insensitive)
            if (policy != null && !string.IsNullOrWhiteSpace(targetMonarchName) && policy.PolicyByMonarchName.TryGetValue(targetMonarchName, out var standingByName))
                return standingByName;

            // 6. Default standing (Hostile)
            return policy?.DefaultStanding ?? IffStanding.Hostile;
        }
    }
}
