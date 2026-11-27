using System;
using System.Globalization;
using System.Linq;
using ACE.Common;
using ACE.Database;
using ACE.Entity.Enum;
using ACE.Server.Economy;
using ACE.Server.Managers;
using ACE.Server.Network;
using ACE.Server.Vehicles;
using ACE.Server.Vehicles.AirDefense;
using ACE.Server.WorldObjects;

namespace ACE.Server.Command.Handlers
{
    public static class TownCommands
    {
        public static uint ResolveEffectiveMonarchId(Player player)
        {
            if (player == null)
                return 0u;

            if (player.Allegiance?.Monarch?.PlayerGuid.Full is uint mGuid && mGuid != 0)
                return mGuid;

            if (player.Allegiance?.MonarchId is uint aMonarch && aMonarch != 0)
                return aMonarch;

            if (player.MonarchId is uint pMonarch && pMonarch != 0)
                return pMonarch;

            return player.Guid.Full;
        }

        public static bool IsAllegianceMonarch(Player player)
        {
            if (player == null)
                return false;

            if (player.PatronId != null)
                return false;

            if (player.AllegianceNode != null && !player.AllegianceNode.IsMonarch)
                return false;

            var effMonarch = ResolveEffectiveMonarchId(player);
            return effMonarch != 0 && effMonarch == player.Guid.Full;
        }

        public static bool CanModifyTownPolicy(Player player, uint townId)
        {
            if (player == null || townId == 0)
                return false;

            var state = TownEconomyManager.GetTownState(townId);
            if (state == null)
                return false;

            uint owner;
            lock (state.SyncRoot)
                owner = state.Control.OwnerMonarchId;

            return owner != 0 && IsAllegianceMonarch(player) && ResolveEffectiveMonarchId(player) == owner;
        }

        public static bool CanExecuteTownLogistics(Player player, uint townId)
        {
            if (player == null || townId == 0)
                return false;

            var state = TownEconomyManager.GetTownState(townId);
            if (state == null)
                return false;

            uint owner;
            lock (state.SyncRoot)
                owner = state.Control.OwnerMonarchId;

            return owner != 0 && ResolveEffectiveMonarchId(player) == owner;
        }

        [CommandHandler("town", AccessLevel.Player, CommandHandlerFlag.RequiresWorld, 0,
            "Inspect and govern Allegiance-controlled towns.",
            "town <info|claim|tariff|price|tillcap|transfer|diplomacy|bounty> ...")]
        public static void HandleTown(Session session, params string[] parameters)
        {
            var player = session?.Player;
            ExecuteTownCommand(player, parameters, out var message);
            CommandHandlerHelper.WriteOutputInfo(session, message, ChatMessageType.Broadcast);
        }

        public static bool ExecuteTownCommand(Player player, string[] parameters, out string message)
        {
            if (player == null)
            {
                message = "Player context required.";
                return false;
            }

            if (parameters == null || parameters.Length == 0)
            {
                return HandleInfo(player, Array.Empty<string>(), out message);
            }

            var sub = parameters[0].Trim().ToLowerInvariant();
            switch (sub)
            {
                case "info":
                case "status":
                    return HandleInfo(player, parameters.Skip(1).ToArray(), out message);
                case "claim":
                    return HandleClaim(player, parameters.Skip(1).ToArray(), out message);
                case "tariff":
                    return HandleTariff(player, parameters.Skip(1).ToArray(), out message);
                case "price":
                    return HandlePrice(player, parameters.Skip(1).ToArray(), out message);
                case "tillcap":
                    return HandleTillCap(player, parameters.Skip(1).ToArray(), out message);
                case "transfer":
                    return HandleTransfer(player, parameters.Skip(1).ToArray(), out message);
                case "diplomacy":
                    return HandleDiplomacy(player, parameters.Skip(1).ToArray(), out message);
                case "bounty":
                    return HandleBounty(player, parameters.Skip(1).ToArray(), out message);
                default:
                    message = "Usage: @town <info|claim|tariff|price|tillcap|transfer|diplomacy|bounty> ...";
                    return false;
            }
        }

        private static TownDefinition ResolveTownArg(Player player, string arg)
        {
            if (string.IsNullOrWhiteSpace(arg))
                return TownRegistry.ResolveTown(player);

            if (uint.TryParse(arg.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var id))
                return TownRegistry.GetById(id);

            return TownRegistry.FindByName(arg.Replace('_', ' '));
        }

        private static bool HandleInfo(Player player, string[] args, out string message)
        {
            var townArg = args.Length > 0 ? string.Join(' ', args) : null;
            var def = ResolveTownArg(player, townArg);
            if (def == null)
            {
                message = "Could not resolve town. Stand near a town or pass a valid town name/ID.";
                return false;
            }

            var snap = SiegeManager.GetSiegeState(def.TownId);
            if (snap == null)
            {
                message = $"Town state unavailable for {def.Name}.";
                return false;
            }

            var (buyMul, sellMul) = TownEconomyManager.GetTariffs(def.TownId);
            var tillCap = TownEconomyManager.GetTownTillCap(def.TownId);
            var spendable = TownEconomyManager.GetSpendableTreasuryPyreals(def.TownId);
            var drainRate = TownRegistry.GetSupplyDrainPerHour(def.Tier);

            message =
                $"[{def.Name} (#{def.TownId}, {def.Tier}, {def.Continent})] State: {snap.State} | Owner Monarch: {snap.OwnerMonarchId} | " +
                $"Attacker: {snap.AttackerMonarchId} | Hold: {snap.HoldElapsedSec:0}/{SiegeManager.HoldDurationSec:0}s | " +
                $"Supply: {snap.SupplyMeterSec:0}/{SiegeManager.SupplyMeterMaxSec:0}s ({drainRate} SP/hr) | " +
                $"Treasury: {snap.TreasuryPyreals:N0}p (Spendable: {spendable:N0}p, Escrow: {snap.EscrowPyreals:N0}p, Reserve: {snap.ClearinghouseReservePyreals:N0}p) | " +
                $"Tariffs: Buy {buyMul:0.00}x / Sell {sellMul:0.00}x | TillCap: {tillCap:N0}p.";
            return true;
        }

        private static bool HandleClaim(Player player, string[] args, out string message)
        {
            var townArg = args.Length > 0 ? string.Join(' ', args) : null;
            var def = ResolveTownArg(player, townArg);
            if (def == null)
            {
                message = "Could not resolve town to claim.";
                return false;
            }

            if (!IsAllegianceMonarch(player))
            {
                message = "Only an Allegiance Monarch may submit a Town Charter claim.";
                return false;
            }

            if (player.Location == null || player.Location.Indoors)
            {
                message = $"You must be outdoors within {SiegeManager.ControlRingRadiusM:0}m of {def.Name}'s Town Control Node to submit a claim.";
                return false;
            }

            bool withinRing;
            if (SiegeManager.TryGetHydratedControlNode(def.TownId, out var node))
            {
                withinRing = node.IsPlayerInsideControlRing(player);
            }
            else
            {
                var (px, py, _) = Vehicle.ToGlobal(player.Location);
                var dx = px - def.WorldX;
                var dy = py - def.WorldY;
                withinRing = SiegeManager.IsWithinControlRing((float)Math.Sqrt(dx * dx + dy * dy));
            }

            if (!withinRing)
            {
                message = $"You must stand within {SiegeManager.ControlRingRadiusM:0}m of {def.Name}'s Town Control Node to claim it.";
                return false;
            }

            var charterItem = FindTownCharterItem(player);
            bool hasCharter = charterItem != null;
            if (!SiegeManager.TryStartClaim(def.TownId, player, hasCharter, out message))
                return false;

            ConsumeCharterItem(player, charterItem);
            return true;
        }

        internal static WorldObject FindTownCharterItem(Player player)
        {
            if (player?.Inventory == null)
                return null;
            return FindTownCharterInContainer(player);
        }

        private static string SafeGetWeenieClassName(WorldObject wo)
        {
            if (wo == null || DatabaseManager.World == null || ConfigManager.Config == null)
                return null;

            try
            {
                return wo.WeenieClassName;
            }
            catch
            {
                return null;
            }
        }

        private static WorldObject FindTownCharterInContainer(Container container)
        {
            if (container?.Inventory == null)
                return null;

            foreach (var wo in container.Inventory.Values)
            {
                if (wo == null || wo.IsDestroyed) continue;
                if (wo.WeenieClassId == TownEconomyManager.ParchmentWcid)
                    return wo;
                if (!string.IsNullOrWhiteSpace(wo.Name) && wo.Name.Contains("Town Charter", StringComparison.OrdinalIgnoreCase))
                    return wo;
                var weenieClassName = SafeGetWeenieClassName(wo);
                if (!string.IsNullOrWhiteSpace(weenieClassName) && weenieClassName.Contains("charter", StringComparison.OrdinalIgnoreCase))
                    return wo;
                if (wo is Container sub)
                {
                    var nested = FindTownCharterInContainer(sub);
                    if (nested != null)
                        return nested;
                }
            }
            return null;
        }

        internal static void ConsumeCharterItem(Player player, WorldObject charterItem)
        {
            if (player == null || charterItem == null)
                return;

            if (player.Session?.Network != null)
            {
                player.TryConsumeFromInventoryWithNetworking(charterItem, 1);
                return;
            }

            int stack = charterItem.StackSize ?? 1;
            if (stack > 1)
            {
                charterItem.StackSize = stack - 1;
            }
            else
            {
                player.TryRemoveFromInventory(charterItem.Guid, out _);
                try { charterItem.Destroy(false); } catch (NullReferenceException) { }
            }
        }

        private static bool HandleTariff(Player player, string[] args, out string message)
        {
            if (args.Length < 3)
            {
                message = "Usage: @town tariff <town> <buyMul> <sellMul>";
                return false;
            }

            if (!float.TryParse(args[^2], NumberStyles.Float, CultureInfo.InvariantCulture, out var buyMul) ||
                !float.TryParse(args[^1], NumberStyles.Float, CultureInfo.InvariantCulture, out var sellMul))
            {
                message = "Invalid tariff multipliers. Usage: @town tariff <town> <buyMul> <sellMul>";
                return false;
            }

            var townName = string.Join(' ', args.Take(args.Length - 2));
            var def = ResolveTownArg(player, townName);
            if (def == null)
            {
                message = $"Unknown town '{townName}'.";
                return false;
            }

            if (!CanModifyTownPolicy(player, def.TownId))
            {
                message = $"Rejected: Only the owning Allegiance Monarch may modify tariffs for {def.Name}.";
                return false;
            }

            TownEconomyManager.SetTownTariffs(def.TownId, buyMul, sellMul);
            var (actualBuy, actualSell) = TownEconomyManager.GetTariffs(def.TownId);
            message = $"Updated {def.Name} tariffs to Buy {actualBuy:0.00}x / Sell {actualSell:0.00}x.";
            return true;
        }

        private static bool HandlePrice(Player player, string[] args, out string message)
        {
            if (args.Length < 4)
            {
                message = "Usage: @town price <town> <vendorGuid> <itemWcid> <price|clear>";
                return false;
            }

            var priceArg = args[^1].Trim();
            int? priceOverride = null;
            if (!string.Equals(priceArg, "clear", StringComparison.OrdinalIgnoreCase))
            {
                if (!int.TryParse(priceArg, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsedPrice) || parsedPrice <= 0)
                {
                    message = "Price override must be a positive integer or 'clear'.";
                    return false;
                }
                priceOverride = parsedPrice;
            }

            if (!uint.TryParse(args[^2], NumberStyles.Integer, CultureInfo.InvariantCulture, out var itemWcid) || itemWcid == 0)
            {
                message = "Invalid item WCID.";
                return false;
            }

            var vendorRaw = args[^3].Trim();
            uint vendorGuid = 0;
            if (vendorRaw.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
                uint.TryParse(vendorRaw[2..], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out vendorGuid);
            else
                uint.TryParse(vendorRaw, NumberStyles.Integer, CultureInfo.InvariantCulture, out vendorGuid);

            if (vendorGuid == 0)
            {
                message = "Invalid vendor GUID.";
                return false;
            }

            var townName = string.Join(' ', args.Take(args.Length - 3));
            var def = ResolveTownArg(player, townName);
            if (def == null)
            {
                message = $"Unknown town '{townName}'.";
                return false;
            }

            if (!CanModifyTownPolicy(player, def.TownId))
            {
                message = $"Rejected: Only the owning Allegiance Monarch may set vendor prices in {def.Name}.";
                return false;
            }

            TownEconomyManager.SetVendorPriceOverride(def.TownId, vendorGuid, itemWcid, priceOverride);
            message = priceOverride.HasValue
                ? $"Set {def.Name} vendor 0x{vendorGuid:X8} WCID {itemWcid} price override to {priceOverride.Value:N0}p."
                : $"Cleared {def.Name} vendor 0x{vendorGuid:X8} WCID {itemWcid} price override.";
            return true;
        }

        private static bool HandleTillCap(Player player, string[] args, out string message)
        {
            if (args.Length < 2)
            {
                message = "Usage: @town tillcap <town> <capPyreals>";
                return false;
            }

            if (!long.TryParse(args[^1], NumberStyles.Integer, CultureInfo.InvariantCulture, out var capPyreals) || capPyreals < 0)
            {
                message = "Till cap must be a non-negative integer.";
                return false;
            }

            var townName = string.Join(' ', args.Take(args.Length - 1));
            var def = ResolveTownArg(player, townName);
            if (def == null)
            {
                message = $"Unknown town '{townName}'.";
                return false;
            }

            if (!CanModifyTownPolicy(player, def.TownId))
            {
                message = $"Rejected: Only the owning Allegiance Monarch may set till caps for {def.Name}.";
                return false;
            }

            TownEconomyManager.SetTownTillCap(def.TownId, capPyreals);
            message = $"Set {def.Name} vendor till cap to {capPyreals:N0}p.";
            return true;
        }

        private static bool HandleTransfer(Player player, string[] args, out string message)
        {
            if (args.Length < 3)
            {
                message = "Usage: @town transfer <fromTown> <toTown> <amount>";
                return false;
            }

            if (!long.TryParse(args[^1], NumberStyles.Integer, CultureInfo.InvariantCulture, out var amount) || amount <= 0)
            {
                message = "Transfer amount must be a positive integer.";
                return false;
            }

            var fromDef = ResolveTownArg(player, args[0]);
            var toDef = ResolveTownArg(player, string.Join(' ', args.Skip(1).Take(args.Length - 2)));
            if (fromDef == null || toDef == null)
            {
                message = "Invalid source or destination town.";
                return false;
            }

            if (!CanModifyTownPolicy(player, fromDef.TownId) || !CanModifyTownPolicy(player, toDef.TownId))
            {
                message = "Rejected: Only the Allegiance Monarch owning BOTH towns may transfer treasury funds.";
                return false;
            }

            var monarchId = ResolveEffectiveMonarchId(player);
            if (!TownEconomyManager.TryTransferTreasury(fromDef.TownId, toDef.TownId, monarchId, amount, out var err))
            {
                message = err;
                return false;
            }

            message = $"Transferred {amount:N0}p from {fromDef.Name} to {toDef.Name}.";
            return true;
        }

        private static bool HandleDiplomacy(Player player, string[] args, out string message)
        {
            if (args.Length < 2)
            {
                message = "Usage: @town diplomacy <targetMonarchId|Name> <friendly|neutral|hostile>";
                return false;
            }

            if (!IsAllegianceMonarch(player))
            {
                message = "Rejected: Only an Allegiance Monarch may modify GuildRadarPolicy IFF diplomacy.";
                return false;
            }

            var standingStr = args[^1].Trim().ToLowerInvariant();
            IffStanding standing;
            switch (standingStr)
            {
                case "friendly":
                    standing = IffStanding.Friendly;
                    break;
                case "neutral":
                    standing = IffStanding.Neutral;
                    break;
                case "hostile":
                    standing = IffStanding.Hostile;
                    break;
                default:
                    message = "Standing must be 'friendly', 'neutral', or 'hostile'.";
                    return false;
            }

            var targetArg = string.Join(' ', args.Take(args.Length - 1)).Trim();
            if (string.IsNullOrWhiteSpace(targetArg))
            {
                message = "Target Monarch ID or name required.";
                return false;
            }

            var monarchId = ResolveEffectiveMonarchId(player);
            var policy = RadarIff.GetOrCreateMonarchPolicy(monarchId);

            if (uint.TryParse(targetArg, NumberStyles.Integer, CultureInfo.InvariantCulture, out var targetMonarchId) && targetMonarchId != 0)
            {
                policy.SetStanding(targetMonarchId, standing);
                var targetPlayer = PlayerManager.FindByGuid(targetMonarchId);
                if (!string.IsNullOrWhiteSpace(targetPlayer?.Name))
                    policy.SetStanding(targetPlayer.Name, standing);
            }
            else
            {
                policy.SetStanding(targetArg, standing);
                var targetPlayer = PlayerManager.FindByName(targetArg);
                if (targetPlayer is Player tp)
                {
                    var resolvedTargetMonarch = ResolveEffectiveMonarchId(tp);
                    if (resolvedTargetMonarch != 0)
                        policy.SetStanding(resolvedTargetMonarch, standing);
                }
            }

            SiegeManager.SyncMonarchRadarPolicies(monarchId);
            message = $"Updated Monarch {monarchId} GuildRadarPolicy: '{targetArg}' is now {standing}.";
            return true;
        }

        private static bool HandleBounty(Player player, string[] args, out string message)
        {
            if (args.Length < 4)
            {
                message = "Usage: @town bounty <town> <itemWcid> <rewardPyreals> <maxQty> [commodityId]";
                return false;
            }

            // Optional trailing commodityId if non-numeric
            int numericEnd = args.Length;
            string commodityId = null;
            if (args.Length >= 5 && !int.TryParse(args[^1], NumberStyles.Integer, CultureInfo.InvariantCulture, out _))
            {
                commodityId = args[^1];
                numericEnd = args.Length - 1;
            }

            if (numericEnd < 4 ||
                !uint.TryParse(args[numericEnd - 3], NumberStyles.Integer, CultureInfo.InvariantCulture, out var itemWcid) ||
                !long.TryParse(args[numericEnd - 2], NumberStyles.Integer, CultureInfo.InvariantCulture, out var rewardPyreals) ||
                !int.TryParse(args[numericEnd - 1], NumberStyles.Integer, CultureInfo.InvariantCulture, out var maxQty))
            {
                message = "Usage: @town bounty <town> <itemWcid> <rewardPyreals> <maxQty> [commodityId]";
                return false;
            }

            var townName = string.Join(' ', args.Take(numericEnd - 3));
            var def = ResolveTownArg(player, townName);
            if (def == null)
            {
                message = $"Unknown town '{townName}'.";
                return false;
            }

            if (!CanModifyTownPolicy(player, def.TownId))
            {
                message = $"Rejected: Only the owning Allegiance Monarch may configure procurement bounties in {def.Name}.";
                return false;
            }

            var monarchId = ResolveEffectiveMonarchId(player);
            TownEconomyManager.SetProcurementBountyOrder(def.TownId, itemWcid, commodityId ?? $"trophy_{itemWcid}", rewardPyreals, maxQty, monarchId);
            message = maxQty > 0 && rewardPyreals > 0
                ? $"Posted {def.Name} bounty: WCID {itemWcid} -> {rewardPyreals:N0}p (qty {maxQty})."
                : $"Cleared {def.Name} bounty for WCID {itemWcid}.";
            return true;
        }
    }
}
