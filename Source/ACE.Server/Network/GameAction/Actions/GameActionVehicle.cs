using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using System.Threading;
using ACE.Database;
using ACE.Entity;
using ACE.Entity.Enum;
using ACE.Entity.Enum.Properties;
using ACE.Entity.Models;
using ACE.Server.Command.Handlers;
using ACE.Server.Economy;
using ACE.Server.Factories;
using ACE.Server.Managers;
using ACE.Server.Network.GameMessages.Messages;
using ACE.Server.Vehicles;
using ACE.Server.Vehicles.Deployables;
using ACE.Server.WorldObjects;

namespace ACE.Server.Network.GameAction.Actions
{
    /// <summary>
    /// HBV1 vehicle game actions (holtburger vehicles fork). A payload without the HBV1 tag, or any vehicle action while
    /// the vehicles_enabled property is off, is dropped silently; pilot actions need the session's pilot bit.
    /// </summary>
    public static class GameActionVehicle
    {
        [GameAction(GameActionType.VehicleClientCapabilities)]
        public static void HandleCapabilities(ClientMessage message, Session session)
        {
            if (VehicleWire.ReadC2S(VehicleWire.OpClientCapabilities, message.Payload) is VehicleClientCapabilities msg)
                VehicleManager.HandleCapabilities(session, msg);
        }

        [GameAction(GameActionType.VehicleBoard)]
        public static void HandleBoard(ClientMessage message, Session session)
        {
            if (!VehicleManager.Enabled) return;
            if (VehicleWire.ReadC2S(VehicleWire.OpBoard, message.Payload) is VehicleBoard msg)
                VehicleManager.HandleBoard(session, msg);
        }

        [GameAction(GameActionType.VehicleExit)]
        public static void HandleExit(ClientMessage message, Session session)
        {
            if (VehicleWire.ReadC2S(VehicleWire.OpExit, message.Payload) is VehicleExit msg)
                VehicleManager.HandleExit(session, msg);
        }

        [GameAction(GameActionType.VehicleInput)]
        public static void HandleInput(ClientMessage message, Session session)
        {
            if (!VehicleManager.Enabled) return;
            if (VehicleWire.ReadC2S(VehicleWire.OpInput, message.Payload) is VehicleInput msg)
                VehicleManager.HandleInput(session, msg);
        }

        [GameAction(GameActionType.VehicleCargo)]
        public static void HandleCargo(ClientMessage message, Session session)
        {
            if (!VehicleManager.Enabled) return;
            if (VehicleWire.ReadC2S(VehicleWire.OpCargo, message.Payload) is VehicleCargo msg)
                VehicleManager.HandleCargo(session, msg);
        }

        [GameAction(GameActionType.VehicleContainerAction)]
        public static void HandleContainerAction(ClientMessage message, Session session)
        {
            if (!VehicleManager.Enabled) return;
            if (VehicleWire.ReadC2S(VehicleWire.OpContainerAction, message.Payload) is VehicleContainerAction msg)
                VehicleManager.HandleContainerAction(session, msg);
        }

        [GameAction(GameActionType.VehicleTrailerAction)]
        public static void HandleTrailerAction(ClientMessage message, Session session)
        {
            if (!VehicleManager.Enabled) return;
            if (VehicleWire.ReadC2S(VehicleWire.OpTrailerAction, message.Payload) is VehicleTrailerAction msg)
                VehicleManager.HandleTrailerAction(session, msg);
        }

        [GameAction(GameActionType.VehiclePalletJackAction)]
        public static void HandlePalletJackAction(ClientMessage message, Session session)
        {
            if (!VehicleManager.Enabled) return;
            if (VehicleWire.ReadC2S(VehicleWire.OpPalletJackAction, message.Payload) is VehiclePalletJackAction msg)
                VehicleManager.HandlePalletJackAction(session, msg);
        }

        [GameAction(GameActionType.EconomySiegeAction)]
        public static void HandleEconomySiegeAction(ClientMessage message, Session session)
        {
            if (!TownEconomyManager.Enabled && !VehicleManager.Enabled) return;
            if (session?.Player == null || !VehicleManager.HasCap(session, VehicleWire.CapObserve)) return;
            if (VehicleWire.ReadC2S(VehicleWire.OpEconomySiegeAction, message.Payload) is not EconomySiegeAction msg) return;

            var player = session.Player;
            switch (msg.Action)
            {
                case 0: // Query
                    if (msg.TownId != 0)
                        TownEconomyManager.SendTownState(player, msg.TownId);
                    return;

                case 1: // ClaimControlRing
                {
                    if (!TownCommands.IsAllegianceMonarch(player))
                    {
                        session.Network?.EnqueueSend(new GameMessageSystemChat("Only an Allegiance Monarch may submit a Town Charter claim.", ChatMessageType.Broadcast));
                        return;
                    }
                    var def = TownRegistry.GetById(msg.TownId);
                    if (def == null)
                    {
                        session.Network?.EnqueueSend(new GameMessageSystemChat($"Unknown town {msg.TownId}.", ChatMessageType.Broadcast));
                        return;
                    }
                    if (player.Location == null || player.Location.Indoors)
                    {
                        session.Network?.EnqueueSend(new GameMessageSystemChat($"Move outdoors within {SiegeManager.ControlRingRadiusM:0}m of {def.Name}'s Town Control Node.", ChatMessageType.Broadcast));
                        return;
                    }

                    bool withinRing;
                    if (SiegeManager.TryGetHydratedControlNode(def.TownId, out var node))
                    {
                        withinRing = node.IsPlayerInsideControlRing(player);
                    }
                    else
                    {
                        var (px, py, _) = Vehicle.ToGlobal(player.Location);
                        withinRing = SiegeManager.IsWithinControlRing((float)Math.Sqrt(Math.Pow(px - def.WorldX, 2) + Math.Pow(py - def.WorldY, 2)));
                    }
                    if (!withinRing)
                    {
                        session.Network?.EnqueueSend(new GameMessageSystemChat($"Move within {SiegeManager.ControlRingRadiusM:0}m of {def.Name}'s Town Control Node.", ChatMessageType.Broadcast));
                        return;
                    }

                    var charter = TownCommands.FindTownCharterItem(player);
                    if (!SiegeManager.TryStartClaim(def.TownId, player, charter != null, out var err))
                    {
                        session.Network?.EnqueueSend(new GameMessageSystemChat(err, ChatMessageType.Broadcast));
                        return;
                    }
                    TownCommands.ConsumeCharterItem(player, charter);
                    SendSiegeEventAndState(session, def.TownId, kind: 1);
                    return;
                }

                case 2: // DepositSupply
                {
                    uint tid = msg.TownId;
                    ForwardSiegeBeaconDeployable beacon = msg.BeaconGuid != 0
                        ? DeployableManager.GetDeployable(msg.BeaconGuid) as ForwardSiegeBeaconDeployable
                        : null;
                    if (beacon == null && tid != 0)
                    {
                        var hydrated = SiegeManager.GetHydratedEntities(tid);
                        if (hydrated != null && hydrated.BeaconGuid != 0)
                            beacon = DeployableManager.GetDeployable(hydrated.BeaconGuid) as ForwardSiegeBeaconDeployable;
                    }
                    if (beacon == null && msg.BeaconGuid == 0 && player.Location != null)
                    {
                        var (px0, py0, pz0) = Vehicle.ToGlobal(player.Location);
                        var pVec0 = new Vector3((float)px0, (float)py0, (float)pz0);
                        beacon = DeployableManager.GetAll()
                            .OfType<ForwardSiegeBeaconDeployable>()
                            .Where(b => !b.IsDestroyed && !b.IsPacked && !b.IsStowed &&
                                        (tid == 0 || b.ResolveTargetTownId() == tid) &&
                                        (b.Location == null || Vector3.Distance(b.GlobalPosition, pVec0) <= ForwardSiegeBeaconDeployable.DeliveryRadiusM))
                            .OrderBy(b => b.Location == null ? 0f : Vector3.Distance(b.GlobalPosition, pVec0))
                            .FirstOrDefault();
                    }
                    if (beacon == null || beacon.IsDestroyed || beacon.IsPacked || beacon.IsStowed)
                    {
                        session.Network?.EnqueueSend(new GameMessageSystemChat("A deployed Forward Siege Beacon within delivery range is required to deposit supply cargo.", ChatMessageType.Broadcast));
                        return;
                    }

                    uint beaconTownId = beacon.ResolveTargetTownId();
                    if (tid != 0 && beaconTownId != 0 && beaconTownId != tid)
                    {
                        session.Network?.EnqueueSend(new GameMessageSystemChat("Forward Siege Beacon targets a different town.", ChatMessageType.Broadcast));
                        return;
                    }
                    if (tid == 0)
                        tid = beaconTownId;
                    if (beacon.TargetTownId == 0 && tid != 0)
                        beacon.TargetTownId = tid;

                    if (player.Location == null || player.Location.Indoors)
                    {
                        session.Network?.EnqueueSend(new GameMessageSystemChat($"Move outdoors within {ForwardSiegeBeaconDeployable.DeliveryRadiusM:0}m of the Forward Siege Beacon.", ChatMessageType.Broadcast));
                        return;
                    }

                    var (px, py, pz) = Vehicle.ToGlobal(player.Location);
                    var playerPos = new Vector3((float)px, (float)py, (float)pz);
                    if (beacon.Location != null && Vector3.Distance(beacon.GlobalPosition, playerPos) > ForwardSiegeBeaconDeployable.DeliveryRadiusM)
                    {
                        session.Network?.EnqueueSend(new GameMessageSystemChat($"Move within {ForwardSiegeBeaconDeployable.DeliveryRadiusM:0}m of the Forward Siege Beacon.", ChatMessageType.Broadcast));
                        return;
                    }

                    const double serverSupplyPointsPerPallet = 100.0;
                    const double serverSupplyPointsPerInventoryItem = 25.0;
                    string lastErr = null;
                    bool delivered = false;

                    foreach (var container in DeployableManager.GetAll().OfType<IsoContainerDeployable>())
                    {
                        if (container.IsDestroyed || container.IsPacked) continue;
                        if (container.Location != null && Vector3.Distance(beacon.GlobalPosition, container.Position) > ForwardSiegeBeaconDeployable.DeliveryRadiusM)
                            continue;
                        if (!ForwardSiegeBeaconDeployable.IsAuthorizedForSupplyUnit(container, player, allowUnowned: true))
                        {
                            lastErr = "Target ISO container belongs to another Allegiance.";
                            continue;
                        }
                        if (container.DoorProgress < 0.8f)
                        {
                            lastErr = "Open the ISO container doors before unloading supply cargo.";
                            continue;
                        }
                        if (beacon.TryAcceptContainer(container, player, serverSupplyPointsPerPallet, out _, out var containerErr, requireOpenDoors: true))
                        {
                            delivered = true;
                            break;
                        }
                        if (!string.IsNullOrEmpty(containerErr))
                            lastErr = containerErr;
                    }

                    if (!delivered)
                    {
                        foreach (var dep in DeployableManager.GetAll())
                        {
                            if (dep == null || dep.IsDestroyed || dep.IsPacked || dep.IsStowed || dep.OriginLandblockId == 0) continue;
                            if (dep is not ProspectingDeployable pd || pd.Kind != DeployableKind.CoreSampleCrate)
                                continue;
                            if (!ForwardSiegeBeaconDeployable.IsAuthorizedForSupplyUnit(dep, player, allowUnowned: false))
                            {
                                lastErr = "Target supply crate belongs to another Allegiance.";
                                continue;
                            }
                            if (dep.Location != null && Vector3.Distance(beacon.GlobalPosition, dep.GlobalPosition) > ForwardSiegeBeaconDeployable.DeliveryRadiusM)
                                continue;
                            if (beacon.TryAcceptCargoUnit(dep, player, serverSupplyPointsPerPallet, out var unitErr))
                            {
                                delivered = true;
                                break;
                            }
                            if (!string.IsNullOrEmpty(unitErr))
                                lastErr = unitErr;
                        }
                    }

                    if (!delivered && player.Inventory != null)
                    {
                        foreach (var invItem in CollectInventorySupplyCandidates(player))
                        {
                            if (beacon.TryAcceptInventoryItem(invItem, player, serverSupplyPointsPerInventoryItem, out var itemErr))
                            {
                                delivered = true;
                                break;
                            }
                            if (!string.IsNullOrEmpty(itemErr))
                                lastErr = itemErr;
                        }
                    }

                    if (!delivered)
                    {
                        session.Network?.EnqueueSend(new GameMessageSystemChat(
                            lastErr ?? "No valid physical supply crate or container cargo with >= 1,500m origin provenance found within delivery range.",
                            ChatMessageType.Broadcast));
                        return;
                    }

                    SendSiegeEventAndState(session, tid, kind: 3);
                    return;
                }

                case 3: // DeployBeacon
                {
                    if (player.Location == null || player.Location.Indoors)
                    {
                        session.Network?.EnqueueSend(new GameMessageSystemChat("Forward Siege Beacons must be deployed outdoors.", ChatMessageType.Broadcast));
                        return;
                    }
                    var snap = SiegeManager.GetSiegeState(msg.TownId);
                    if (snap == null)
                    {
                        session.Network?.EnqueueSend(new GameMessageSystemChat($"Unknown town {msg.TownId}.", ChatMessageType.Broadcast));
                        return;
                    }
                    uint actorMonarch = TownCommands.ResolveEffectiveMonarchId(player);
                    if (snap.OwnerMonarchId != 0 && actorMonarch == snap.OwnerMonarchId)
                    {
                        session.Network?.EnqueueSend(new GameMessageSystemChat("Defending Allegiance cannot deploy an attack siege beacon on its own town.", ChatMessageType.Broadcast));
                        return;
                    }
                    if (DeployableManager.SpawnDeployable(ForwardSiegeBeaconDeployable.ForwardSiegeBeaconWeenieClassId, player.Location, player) is not ForwardSiegeBeaconDeployable deployed)
                    {
                        session.Network?.EnqueueSend(new GameMessageSystemChat("Failed to deploy Forward Siege Supply Beacon.", ChatMessageType.Broadcast));
                        return;
                    }
                    deployed.TargetTownId = msg.TownId;
                    deployed.AffiliatedTownId = msg.TownId;
                    deployed.AttackerMonarchId = actorMonarch;
                    SendSiegeEventAndState(session, msg.TownId, kind: 0);
                    return;
                }

                case 4: // WithdrawEscrow
                {
                    if (!TownCommands.CanModifyTownPolicy(player, msg.TownId))
                    {
                        session.Network?.EnqueueSend(new GameMessageSystemChat("Rejected: Only the owning Allegiance Monarch may withdraw town funds.", ChatMessageType.Broadcast));
                        return;
                    }
                    var snap = SiegeManager.GetSiegeState(msg.TownId);
                    if (snap == null)
                    {
                        session.Network?.EnqueueSend(new GameMessageSystemChat($"Unknown town {msg.TownId}.", ChatMessageType.Broadcast));
                        return;
                    }
                    if (snap.State is "CONTESTED_HOLD" or "STARVING")
                    {
                        session.Network?.EnqueueSend(new GameMessageSystemChat("Rejected: Town treasury escrow is frozen during siege.", ChatMessageType.Broadcast));
                        return;
                    }

                    long available = TownEconomyManager.GetSpendableTreasuryPyreals(msg.TownId);
                    long requested = msg.SupplyPoints > 0 ? msg.SupplyPoints : available;
                    long amount = Math.Min(requested, available);
                    if (amount <= 0)
                    {
                        session.Network?.EnqueueSend(new GameMessageSystemChat($"No spendable treasury funds available to withdraw from {snap.TownName}.", ChatMessageType.Broadcast));
                        TownEconomyManager.SendTownState(player, msg.TownId);
                        return;
                    }

                    int neededSlots = (int)((amount + 24_999L) / 25_000L);
                    if (player.Inventory == null || player.GetFreeInventorySlots() < neededSlots)
                    {
                        session.Network?.EnqueueSend(new GameMessageSystemChat("Rejected: Inventory is full and cannot hold withdrawn Pyreals.", ChatMessageType.Broadcast));
                        TownEconomyManager.SendTownState(player, msg.TownId);
                        return;
                    }

                    if (!TownEconomyManager.TryWithdrawFromTownTill(msg.TownId, amount, "WithdrawEscrow", out var err))
                    {
                        session.Network?.EnqueueSend(new GameMessageSystemChat(err ?? "Treasury withdrawal failed.", ChatMessageType.Broadcast));
                        TownEconomyManager.SendTownState(player, msg.TownId);
                        return;
                    }

                    if (!TryDeliverPyrealsToPlayer(player, amount))
                    {
                        TownEconomyManager.DepositToTownTill(msg.TownId, amount, "WithdrawEscrowRollback");
                        session.Network?.EnqueueSend(new GameMessageSystemChat("Rejected: Inventory cannot accept withdrawn Pyreal stacks (funds refunded to treasury).", ChatMessageType.Broadcast));
                        TownEconomyManager.SendTownState(player, msg.TownId);
                        return;
                    }

                    session.Network?.EnqueueSend(new GameMessageSystemChat($"Withdrew {amount:N0}p from {snap.TownName} treasury.", ChatMessageType.Broadcast));
                    TownEconomyManager.SendTownState(player, msg.TownId);
                    TownEconomyManager.BroadcastTownState(msg.TownId);
                    return;
                }
            }
        }

        private static void SendSiegeEventAndState(Session session, uint townId, byte kind)
        {
            var snap = SiegeManager.GetSiegeState(townId);
            if (snap != null)
            {
                VehicleManager.SendTo(null, session, new EconomySiegeEventMsg
                {
                    TownId = townId,
                    Kind = kind,
                    ControlState = TownEconomyManager.MapControlStateByte(snap.State),
                    OwnerMonarchId = snap.OwnerMonarchId,
                    AttackerMonarchId = snap.AttackerMonarchId,
                    HoldElapsedSec = (uint)Math.Max(0.0, snap.HoldElapsedSec),
                    SupplyMeterSec = (uint)Math.Max(0.0, snap.SupplyMeterSec),
                    StarvingSec = (uint)Math.Max(0.0, snap.StarvingSec),
                    TreasurySpoils = (ulong)Math.Max(0L, snap.AttackerSpoilsPyreals),
                });
            }
            if (session?.Player != null)
                TownEconomyManager.SendTownState(session.Player, townId);
        }

        [GameAction(GameActionType.IndustryProspecting)]
        public static void HandleIndustryProspecting(ClientMessage message, Session session)
        {
            if (!TownEconomyManager.Enabled && !VehicleManager.Enabled) return;
            if (session?.Player == null || !VehicleManager.HasCap(session, VehicleWire.CapObserve)) return;
            if (VehicleWire.ReadC2S(VehicleWire.OpIndustryProspecting, message.Payload) is not IndustryProspecting msg) return;

            var result = GeologyService.HandleProspectingRequest(session.Player, msg, out var error);
            if (result != null)
            {
                VehicleManager.SendTo(null, session, result);
            }
            else if (!string.IsNullOrEmpty(error))
            {
                session.Network?.EnqueueSend(new GameMessageSystemChat(error, ChatMessageType.Broadcast));
            }
        }

        [GameAction(GameActionType.IndustryFacilityAction)]
        public static void HandleIndustryFacilityAction(ClientMessage message, Session session)
        {
            if (!TownEconomyManager.Enabled && !VehicleManager.Enabled) return;
            if (session?.Player == null || !VehicleManager.HasCap(session, VehicleWire.CapObserve)) return;
            if (VehicleWire.ReadC2S(VehicleWire.OpIndustryFacilityAction, message.Payload) is not IndustryFacilityAction msg) return;

            var stateMsg = IndustryManager.HandleFacilityAction(session.Player, msg, out var error);
            if (stateMsg != null)
            {
                var dep = Vehicles.Deployables.DeployableManager.GetDeployable(msg.FacilityGuid);
                if (dep?.Location != null)
                    VehicleManager.BroadcastNear(dep.Location, 600.0, session.Player, () => stateMsg);
                else
                    VehicleManager.SendTo(null, session, stateMsg);
            }
            else if (!string.IsNullOrEmpty(error))
            {
                session.Network?.EnqueueSend(new GameMessageSystemChat(error, ChatMessageType.Broadcast));
            }
        }

        [GameAction(GameActionType.LogisticsConvoyOrder)]
        public static void HandleLogisticsConvoyOrder(ClientMessage message, Session session)
        {
            if (!TownEconomyManager.Enabled && !VehicleManager.Enabled) return;
            if (session?.Player == null || !VehicleManager.HasCap(session, VehicleWire.CapObserve)) return;
            if (VehicleWire.ReadC2S(VehicleWire.OpLogisticsConvoyOrder, message.Payload) is not LogisticsConvoyOrder msg) return;

            var stateMsg = LogisticsEngine.HandleConvoyOrder(session.Player, msg, out var error);
            if (stateMsg != null)
            {
                VehicleManager.SendTo(null, session, stateMsg);
            }
            else if (!string.IsNullOrEmpty(error))
            {
                session.Network?.EnqueueSend(new GameMessageSystemChat(error, ChatMessageType.Broadcast));
            }
        }

        [GameAction(GameActionType.EconomyMonarchOrder)]
        public static void HandleEconomyMonarchOrder(ClientMessage message, Session session)
        {
            if (!TownEconomyManager.Enabled && !VehicleManager.Enabled) return;
            if (session?.Player == null || !VehicleManager.HasCap(session, VehicleWire.CapObserve)) return;
            if (VehicleWire.ReadC2S(VehicleWire.OpEconomyMonarchOrder, message.Payload) is not EconomyMonarchOrder msg) return;

            var reply = TownEconomyManager.HandleMonarchOrderAction(session.Player, msg, out var error);
            if (reply != null)
            {
                VehicleManager.SendTo(null, session, reply);
                if (msg.TownId != 0 && msg.Action is 1 or 2 or 3 or 4)
                    TownEconomyManager.SendTownState(session.Player, msg.TownId);
            }
            else if (!string.IsNullOrEmpty(error))
            {
                session.Network?.EnqueueSend(new GameMessageSystemChat(error, ChatMessageType.Broadcast));
            }
        }

        private static uint _fallbackWireCoinGuid = 0x75900000u;

        private static IEnumerable<WorldObject> CollectInventorySupplyCandidates(Container root)
        {
            if (root?.Inventory == null) yield break;
            foreach (var item in root.Inventory.Values.ToArray())
            {
                if (item == null || item.IsDestroyed) continue;
                if (item is Container sub)
                {
                    foreach (var nested in CollectInventorySupplyCandidates(sub))
                        yield return nested;
                }
                else
                {
                    if (item.WeenieType == WeenieType.Coin || item.ItemType is ItemType.Money or ItemType.PromissoryNote)
                        continue;
                    var origin = (uint)(item.GetProperty(PropertyInt.OriginLandblockId) ?? 0);
                    if (origin != 0)
                        yield return item;
                }
            }
        }

        private static bool TryDeliverPyrealsToPlayer(Player player, long totalPyreals)
        {
            if (player == null || totalPyreals <= 0)
                return false;

            int neededSlots = (int)((totalPyreals + 24_999L) / 25_000L);
            if (player.Inventory == null || player.GetFreeInventorySlots() < neededSlots)
                return false;

            var addedStacks = new List<WorldObject>();
            long remaining = totalPyreals;
            bool failed = false;

            while (remaining > 0)
            {
                WorldObject coinStack = null;
                if (DatabaseManager.World != null)
                {
                    try { coinStack = WorldObjectFactory.CreateNewWorldObject(TownEconomyManager.PyrealWcid); }
                    catch { coinStack = null; }
                }

                if (coinStack == null)
                {
                    ObjectGuid coinGuid;
                    try { coinGuid = GuidManager.NewDynamicGuid(); }
                    catch (NullReferenceException) { coinGuid = new ObjectGuid(Interlocked.Increment(ref _fallbackWireCoinGuid)); }

                    var coinWeenie = new Weenie
                    {
                        WeenieClassId = TownEconomyManager.PyrealWcid,
                        ClassName = "coinstack",
                        WeenieType = WeenieType.Coin,
                        PropertiesInt = new Dictionary<PropertyInt, int>
                        {
                            [PropertyInt.ItemType] = (int)ItemType.Money,
                            [PropertyInt.Value] = 1,
                            [PropertyInt.MaxStackSize] = 25_000,
                            [PropertyInt.StackSize] = 1,
                            [PropertyInt.StackUnitValue] = 1,
                        },
                        PropertiesString = new Dictionary<PropertyString, string>
                        {
                            [PropertyString.Name] = "Pyreal",
                            [PropertyString.PluralName] = "Pyreals",
                        },
                        PropertiesBool = new Dictionary<PropertyBool, bool>(),
                        PropertiesFloat = new Dictionary<PropertyFloat, double>(),
                        PropertiesDID = new Dictionary<PropertyDataId, uint>(),
                        PropertiesInt64 = new Dictionary<PropertyInt64, long>(),
                    };
                    coinStack = new Stackable(coinWeenie, coinGuid);
                }

                int maxStack = coinStack.MaxStackSize ?? 25_000;
                int stackAmt = (int)Math.Min(remaining, maxStack);
                coinStack.SetStackSize(stackAmt);

                bool inserted;
                if (player.Session?.Network != null)
                {
                    inserted = player.TryCreateInInventoryWithNetworking(coinStack);
                }
                else
                {
                    inserted = player.TryAddToInventory(coinStack, out _, burdenCheck: false);
                    if (inserted)
                        player.CoinValue = player.GetInventoryItemsOfTypeWeenieType(WeenieType.Coin).Sum(c => c.Value ?? 0);
                }

                if (!inserted)
                {
                    try { coinStack.Destroy(false); } catch (NullReferenceException) { }
                    failed = true;
                    break;
                }

                addedStacks.Add(coinStack);
                remaining -= stackAmt;
            }

            if (failed)
            {
                foreach (var stack in addedStacks)
                {
                    if (player.Session?.Network != null)
                        player.TryConsumeFromInventoryWithNetworking(stack, stack.StackSize ?? 1);
                    else
                    {
                        player.TryRemoveFromInventory(stack.Guid, out _);
                        try { stack.Destroy(false); } catch (NullReferenceException) { }
                    }
                }
                if (player.Session?.Network == null)
                    player.CoinValue = player.GetInventoryItemsOfTypeWeenieType(WeenieType.Coin).Sum(c => c.Value ?? 0);
                return false;
            }

            return true;
        }
    }
}
