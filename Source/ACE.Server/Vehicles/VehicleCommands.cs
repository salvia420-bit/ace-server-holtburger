using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;

using ACE.Entity;
using ACE.Entity.Enum;
using ACE.Server.Command;
using ACE.Server.Command.Handlers;
using ACE.Server.Entity.Actions;
using ACE.Server.Factories;
using ACE.Server.Managers;
using ACE.Server.Network;
using ACE.Server.WorldObjects;

namespace ACE.Server.Vehicles
{
    /// <summary>Admin commands for the vehicles demo (DESIGN.md §4.1, §4.10).</summary>
    public static class VehicleCommands
    {
        [CommandHandler("vehicle", AccessLevel.Developer, CommandHandlerFlag.RequiresWorld, 1,
            "holtburger vehicles demo.",
            "spawn [profile] [livery] - park a vehicle (hellcat-demo, jeep-mb, semi-379 [0..5]) on open ground 6 m in front of you\n" +
            "despawn [all]            - remove the nearest vehicle (or all)\n" +
            "list                     - list vehicles\n" +
            "terrain                  - the vehicle terrain sampler's height under you (parity check vs the client)\n" +
            "board [seat]             - (debug) seat yourself in the nearest vehicle (seat 0..3 or first open seat)\n" +
            "rearm [all]              - fill the guns, lightning rails and bomb stations of the nearest vehicle (or all) now\n" +
            "infammo [on|off]         - infinite vehicle ammo cheat (server-wide; no argument = show the current state)")]
        public static void HandleVehicle(Session session, params string[] parameters)
        {
            var player = session.Player;
            switch (parameters[0].ToLowerInvariant())
            {
                case "spawn":
                {
                    var key = parameters.Length > 1 ? parameters[1] : "hellcat-demo";
                    byte livery = 0;
                    if (parameters.Length > 2 && byte.TryParse(parameters[2], out var liv))
                        livery = liv;
                    var profile = VehicleProfile.ByKey(key, livery);
                    if (profile == null)
                    {
                        CommandHandlerHelper.WriteOutputInfo(session, $"unknown vehicle profile '{key}' (known: hellcat-demo, jeep-mb, willys-mb, semi-379)");
                        return;
                    }
                    var v = VehicleManager.Spawn(player, profile, out var error);
                    CommandHandlerHelper.WriteOutputInfo(session, v != null
                        ? $"spawned {profile.DisplayName} 0x{v.Guid.Full:X8} at {v.Location.ToLOCString()}"
                        : $"vehicle spawn failed: {error}");
                    return;
                }
                case "despawn":
                {
                    if (parameters.Length > 1 && parameters[1].Equals("all", StringComparison.OrdinalIgnoreCase))
                    {
                        var all = VehicleManager.All.ToList();
                        foreach (var v in all)
                            VehicleManager.Despawn(v, $"@vehicle despawn all by {player.Name}");
                        CommandHandlerHelper.WriteOutputInfo(session, $"despawned {all.Count} vehicle(s)");
                        return;
                    }
                    var nearest = VehicleManager.All.Where(v => v.Location != null).OrderBy(v => v.Location.DistanceTo(player.Location)).FirstOrDefault();
                    if (nearest == null)
                    {
                        CommandHandlerHelper.WriteOutputInfo(session, "no vehicles");
                        return;
                    }
                    VehicleManager.Despawn(nearest, $"@vehicle despawn by {player.Name}");
                    CommandHandlerHelper.WriteOutputInfo(session, $"despawned 0x{nearest.Guid.Full:X8}");
                    return;
                }
                case "list":
                    CommandHandlerHelper.WriteOutputInfo(session, VehicleManager.CostReport());
                    return;
                case "terrain":
                {
                    var (x, y, z) = Vehicle.ToGlobal(player.Location);
                    var g = VehicleTerrain.HeightAt((float)x, (float)y);
                    CommandHandlerHelper.WriteOutputInfo(session,
                        $"terrain at world ({x:0.000}, {y:0.000}) = {g:R} (player z {z:0.000}, cell 0x{player.Location.Cell:X8})");
                    return;
                }
                case "board":
                {
                    var nearest = VehicleManager.All.Where(v => v.Location != null).OrderBy(v => v.Location.DistanceTo(player.Location)).FirstOrDefault();
                    if (nearest == null)
                    {
                        CommandHandlerHelper.WriteOutputInfo(session, "no vehicles");
                        return;
                    }
                    int seat = -1;
                    if (parameters.Length > 1 && int.TryParse(parameters[1], out var requestedSeat))
                    {
                        if (requestedSeat >= 0 && requestedSeat < nearest.SeatOccupants.Length && nearest.SeatOccupants[requestedSeat] == 0)
                        {
                            seat = requestedSeat;
                        }
                        else
                        {
                            seat = nearest.FirstOpenSeat(player.Location);
                        }
                    }
                    else
                    {
                        seat = nearest.FirstOpenSeat(player.Location);
                    }

                    if (seat < 0)
                    {
                        CommandHandlerHelper.WriteOutputInfo(session, "vehicle is full");
                        return;
                    }

                    var caps = session.VehicleCapabilities;
                    session.VehicleCapabilities |= VehicleWire.CapPilot;
                    VehicleManager.HandleBoard(session, new VehicleBoard { Vehicle = nearest.Guid.Full, Seat = (uint)seat });
                    session.VehicleCapabilities = caps | (VehicleManager.IsSeated(player) ? VehicleWire.CapPilot : 0);
                    return;
                }
                case "rearm":
                {
                    var targets = parameters.Length > 1 && parameters[1].Equals("all", StringComparison.OrdinalIgnoreCase)
                        ? VehicleManager.All.ToList()
                        : VehicleManager.All.OrderBy(v => v.Location.DistanceTo(player.Location)).Take(1).ToList();
                    foreach (var v in targets)
                        VehicleManager.RearmNow(v);
                    CommandHandlerHelper.WriteOutputInfo(session, targets.Count == 0 ? "no vehicles" : $"rearmed {targets.Count} vehicle(s)");
                    return;
                }
                case "infammo":
                case "infiniteammo":
                {
                    if (parameters.Length > 1)
                    {
                        var on = parameters[1].ToLowerInvariant() is "on" or "1" or "true" or "yes";
                        PropertyManager.ModifyBool("vehicle_infinite_ammo", on);
                        if (on)
                            foreach (var v in VehicleManager.All.ToList())
                                VehicleManager.RearmNow(v);
                    }
                    CommandHandlerHelper.WriteOutputInfo(session, $"vehicle infinite ammo is {(VehicleWeapons.InfiniteAmmo ? "ON" : "OFF")}");
                    return;
                }
                default:
                    CommandHandlerHelper.WriteOutputInfo(session, "usage: @vehicle spawn [profile] [livery] | despawn [all] | list | terrain | board [seat] | rearm [all] | infammo [on|off]");
                    return;
            }
        }

        [CommandHandler("vehicles", AccessLevel.Developer, CommandHandlerFlag.None, 0,
            "holtburger vehicles: per-vehicle costs (steps, step time, landblock loads, input queue, bytes/s, bolts).")]
        public static void HandleVehicles(Session session, params string[] parameters)
        {
            if (session == null)
            {
                // console thread: read on the world thread
                WorldManager.EnqueueAction(new ActionEventDelegate(() => CommandHandlerHelper.WriteOutputInfo(null, VehicleManager.CostReport())));
                return;
            }
            CommandHandlerHelper.WriteOutputInfo(session, VehicleManager.CostReport());
        }

        [CommandHandler("vehicle-createbench", AccessLevel.Developer, CommandHandlerFlag.None, 1,
            "holtburger vehicles (M3 diagnosis): time WorldObjectFactory.CreateNewWorldObject on the world thread.",
            "<wcid> [count]  - create count (default 5) objects off-world, report each creation time, destroy them")]
        public static void HandleCreateBench(Session session, params string[] parameters)
        {
            if (!uint.TryParse(parameters[0], out var wcid))
                return;
            var count = parameters.Length > 1 && int.TryParse(parameters[1], out var c) ? Math.Clamp(c, 1, 50) : 5;
            WorldManager.EnqueueAction(new ActionEventDelegate(() =>
            {
                var times = new System.Collections.Generic.List<double>();
                string name = null;
                for (var i = 0; i < count; i++)
                {
                    var sw = System.Diagnostics.Stopwatch.StartNew();
                    var wo = WorldObjectFactory.CreateNewWorldObject(wcid);
                    times.Add(sw.Elapsed.TotalMilliseconds);
                    name ??= wo?.Name;
                    wo?.Destroy();
                }
                CommandHandlerHelper.WriteOutputInfo(session, $"createbench wcid {wcid} ({name}): {string.Join(", ", times.Select(t => t.ToString("0.00")))} ms");
            }));
        }

        [CommandHandler("deployable", AccessLevel.Developer, CommandHandlerFlag.RequiresWorld, 1,
            "8-unit modular deployable ecosystem commands.",
            "spawn <wcid> [x y z]              - spawn deployable\n" +
            "preset base                       - deploy Forward Operating Base (8 units)\n" +
            "fuel <guid> <amount>              - refuel power generator with scarabs\n" +
            "monsters <radarGuid> <on|off>     - toggle monster tracking on ground radar\n" +
            "list                              - list active deployables\n" +
            "despawn <guid|all>                - despawn deployable(s)")]
        public static void HandleDeployable(Session session, params string[] parameters)
        {
            var player = session.Player;
            if (parameters.Length == 0)
            {
                CommandHandlerHelper.WriteOutputInfo(session, "usage: @deployable spawn <wcid> [x y z] | preset base | fuel <guid> <amount> | monsters <guid> <on|off> | list | despawn <guid|all>");
                return;
            }

            switch (parameters[0].ToLowerInvariant())
            {
                case "spawn":
                {
                    if (parameters.Length < 2 || !uint.TryParse(parameters[1], out var wcid))
                    {
                        CommandHandlerHelper.WriteOutputInfo(session, "usage: @deployable spawn <wcid> [x y z]");
                        return;
                    }

                    Position spawnPos;
                    if (parameters.Length >= 5 &&
                        float.TryParse(parameters[2], out var sx) &&
                        float.TryParse(parameters[3], out var sy) &&
                        float.TryParse(parameters[4], out var sz))
                    {
                        spawnPos = Vehicle.ToPosition(sx, sy, sz, player.Location?.Rotation ?? System.Numerics.Quaternion.Identity);
                    }
                    else
                    {
                        var heading = player.Location != null ? (float)VehicleManager.HeadingOf(player.Location.Rotation) : 0f;
                        var (px, py, pz) = Vehicle.ToGlobal(player.Location);
                        float fx = (float)px + (float)Math.Sin(heading) * 4.0f;
                        float fy = (float)py + (float)Math.Cos(heading) * 4.0f;
                        var groundZ = VehicleTerrain.Ground(fx, fy);
                        float fz = !double.IsNaN(groundZ) ? (float)groundZ : (float)pz;
                        spawnPos = Vehicle.ToPosition(fx, fy, fz, player.Location?.Rotation ?? System.Numerics.Quaternion.Identity);
                    }

                    var d = Deployables.DeployableManager.SpawnDeployable(wcid, spawnPos, player);
                    if (d != null)
                        CommandHandlerHelper.WriteOutputInfo(session, $"spawned deployable {d.Name} (0x{d.Guid.Full:X8}) at {spawnPos.ToLOCString()}");
                    else
                        CommandHandlerHelper.WriteOutputInfo(session, $"failed to spawn deployable wcid {wcid}");
                    return;
                }
                case "preset":
                {
                    if (parameters.Length > 1 && parameters[1].Equals("base", StringComparison.OrdinalIgnoreCase))
                    {
                        var (px, py, pz) = Vehicle.ToGlobal(player.Location);
                        var rot = player.Location?.Rotation ?? System.Numerics.Quaternion.Identity;

                        var fpPos = Vehicle.ToPosition(px, py, pz, rot);
                        var spPos = Vehicle.ToPosition(px + 8.0, py, pz, rot);
                        var pgPos = Vehicle.ToPosition(px - 8.0, py, pz, rot);
                        var buPos = Vehicle.ToPosition(px, py + 6.0, pz, rot);
                        var grPos = Vehicle.ToPosition(px, py - 6.0, pz, rot);
                        var mtPos = Vehicle.ToPosition(px + 6.0, py + 6.0, pz, rot);
                        var moPos = Vehicle.ToPosition(px - 6.0, py - 6.0, pz, rot);
                        var ltPos = Vehicle.ToPosition(px + 6.0, py - 6.0, pz, rot);

                        Deployables.DeployableManager.SpawnDeployable(4000010, fpPos, player); // Flux Pod
                        Deployables.DeployableManager.SpawnDeployable(4000011, spPos, player); // Solar Panels
                        var gen = Deployables.DeployableManager.SpawnDeployable(4000012, pgPos, player) as Deployables.PowerGeneratorDeployable; // Generator
                        gen?.AddFuel(10);
                        Deployables.DeployableManager.SpawnDeployable(4000013, buPos, player); // Battery
                        Deployables.DeployableManager.SpawnDeployable(4000015, grPos, player); // Ground Radar
                        Deployables.DeployableManager.SpawnDeployable(4000014, mtPos, player); // Missile Turret
                        Deployables.DeployableManager.SpawnDeployable(4000016, moPos, player); // Mortar Turret
                        Deployables.DeployableManager.SpawnDeployable(4000017, ltPos, player); // Laser Turret

                        CommandHandlerHelper.WriteOutputInfo(session, "deployed Forward Operating Base (8 modular units + 10 scarabs fuel) within wireless microgrid volume.");
                        return;
                    }
                    CommandHandlerHelper.WriteOutputInfo(session, "usage: @deployable preset base");
                    return;
                }
                case "fuel":
                {
                    if (parameters.Length < 3)
                    {
                        CommandHandlerHelper.WriteOutputInfo(session, "usage: @deployable fuel <guid> <amount>");
                        return;
                    }

                    uint dGuid;
                    if (parameters[1].StartsWith("0x", StringComparison.OrdinalIgnoreCase))
                        uint.TryParse(parameters[1].Substring(2), System.Globalization.NumberStyles.HexNumber, null, out dGuid);
                    else
                        uint.TryParse(parameters[1], out dGuid);

                    if (!int.TryParse(parameters[2], out var amount))
                    {
                        CommandHandlerHelper.WriteOutputInfo(session, "invalid amount");
                        return;
                    }

                    var d = Deployables.DeployableManager.GetDeployable(dGuid);
                    if (d is Deployables.PowerGeneratorDeployable gen)
                    {
                        gen.AddFuel(amount);
                        CommandHandlerHelper.WriteOutputInfo(session, $"refueled generator 0x{dGuid:X8} with {amount} scarab(s) ({gen.FuelRemaining:0.0}s fuel remaining, {gen.PowerWatts / 1000f:0} kW output)");
                    }
                    else
                    {
                        CommandHandlerHelper.WriteOutputInfo(session, $"deployable 0x{dGuid:X8} not found or is not a Power Generator");
                    }
                    return;
                }
                case "monsters":
                {
                    if (parameters.Length < 3)
                    {
                        CommandHandlerHelper.WriteOutputInfo(session, "usage: @deployable monsters <radarGuid> <on|off>");
                        return;
                    }

                    uint rGuid;
                    if (parameters[1].StartsWith("0x", StringComparison.OrdinalIgnoreCase))
                        uint.TryParse(parameters[1].Substring(2), System.Globalization.NumberStyles.HexNumber, null, out rGuid);
                    else
                        uint.TryParse(parameters[1], out rGuid);

                    var on = parameters[2].ToLowerInvariant() is "on" or "1" or "true" or "yes";
                    var d = Deployables.DeployableManager.GetDeployable(rGuid);
                    if (d is Deployables.GroundRadarDeployable radar)
                    {
                        radar.TargetMonsters = on;
                        CommandHandlerHelper.WriteOutputInfo(session, $"ground radar 0x{rGuid:X8} monster targeting set to {(on ? "ON" : "OFF")}");
                    }
                    else
                    {
                        CommandHandlerHelper.WriteOutputInfo(session, $"deployable 0x{rGuid:X8} not found or is not a Ground Radar");
                    }
                    return;
                }
                case "list":
                {
                    var all = Deployables.DeployableManager.GetAll().ToList();
                    var stations = AirDefense.AirDefenseManager.Stations.ToList();
                    var grids = Deployables.DeployableManager.GetAllGrids();
                    var sb = new System.Text.StringBuilder();
                    sb.AppendLine($"Deployables: {all.Count + stations.Count} active ({stations.Count} radar station(s)), MicroGrids: {grids.Count}");
                    foreach (var d in all)
                    {
                        sb.AppendLine($"  0x{d.Guid.Full:X8} | {d.Kind} (WCID {d.Wcid}) | Pallet: {d.Pallet} | Power: {d.PowerWatts:0}W | Stored: {d.EnergyStoredJoules:0}J | Fuel: {d.FuelRemaining:0}s | Ammo: {d.AmmoRemaining} | Grid: {(d.Grid != null ? "connected" : "none")}");
                    }
                    foreach (var rs in stations)
                    {
                        sb.AppendLine($"  0x{rs.Guid.Full:X8} | RadarStation (WCID {AirDefense.RadarStation.RadarWeenieClassId}) | Active: {rs.IsActive}");
                    }
                    CommandHandlerHelper.WriteOutputInfo(session, sb.ToString().TrimEnd());
                    return;
                }
                case "despawn":
                {
                    if (parameters.Length > 1 && parameters[1].Equals("all", StringComparison.OrdinalIgnoreCase))
                    {
                        int removed = DespawnAllDeployablesAndRadars();
                        CommandHandlerHelper.WriteOutputInfo(session, $"despawned {removed} deployable(s)");
                        return;
                    }

                    if (parameters.Length < 2)
                    {
                        CommandHandlerHelper.WriteOutputInfo(session, "usage: @deployable despawn <guid|all>");
                        return;
                    }

                    uint dGuid;
                    if (parameters[1].StartsWith("0x", StringComparison.OrdinalIgnoreCase))
                        uint.TryParse(parameters[1].Substring(2), System.Globalization.NumberStyles.HexNumber, null, out dGuid);
                    else
                        uint.TryParse(parameters[1], out dGuid);

                    if (DespawnDeployableOrRadarByGuid(dGuid))
                    {
                        CommandHandlerHelper.WriteOutputInfo(session, $"despawned deployable 0x{dGuid:X8}");
                    }
                    else
                    {
                        CommandHandlerHelper.WriteOutputInfo(session, $"deployable 0x{dGuid:X8} not found");
                    }
                    return;
                }
                default:
                    CommandHandlerHelper.WriteOutputInfo(session, "usage: @deployable spawn <wcid> [x y z] | preset base | fuel <guid> <amount> | monsters <guid> <on|off> | list | despawn <guid|all>");
                    return;
            }
        }

        public static int DespawnAllDeployablesAndRadars()
        {
            var all = Deployables.DeployableManager.GetAll().ToList();
            foreach (var d in all)
                d.Destroy();
            var stations = AirDefense.AirDefenseManager.Stations.ToList();
            foreach (var s in stations)
                s.Destroy();
            return all.Count + stations.Count;
        }

        public static bool DespawnDeployableOrRadarByGuid(uint guid)
        {
            var target = Deployables.DeployableManager.GetDeployable(guid);
            if (target != null)
            {
                target.Destroy();
                return true;
            }
            var station = AirDefense.AirDefenseManager.Stations.FirstOrDefault(s => s.Guid.Full == guid);
            if (station != null)
            {
                station.Destroy();
                return true;
            }
            return false;
        }

        [CommandHandler("container", AccessLevel.Developer, CommandHandlerFlag.RequiresWorld, 1,
            "ISO Shipping Container ecosystem administration.",
            "spawn <20|40|40hc|wcid> [x y z]   - spawn container (default 6m in front)\n" +
            "preset fob20                      - 20ft container with FOB-in-a-Box loadout (9 units)\n" +
            "preset fob40                      - 40ft container with FOB loadout\n" +
            "doors <guid> [open|close|toggle]  - control cargo doors and ramp\n" +
            "load <guid> <slot> <wcid> [sub]   - load unit into bay slot\n" +
            "pack <guid> <deployableGuid>      - stow nearby deployable into container\n" +
            "unpack <guid> [slot|all]          - deploy stowed unit(s) onto terrain\n" +
            "stack <lowerGuid> <upperGuid>     - double-stack container atop lower container\n" +
            "list                              - list active ISO containers\n" +
            "despawn <guid|all>                - despawn container(s)")]
        public static void HandleContainer(Session session, params string[] parameters)
        {
            var player = session.Player;
            if (parameters.Length == 0)
            {
                CommandHandlerHelper.WriteOutputInfo(session, "usage: @container spawn | preset | doors | load | pack | unpack | stack | list | despawn");
                return;
            }

            switch (parameters[0].ToLowerInvariant())
            {
                case "spawn":
                {
                    if (parameters.Length < 2)
                    {
                        CommandHandlerHelper.WriteOutputInfo(session, "usage: @container spawn <20|40|40hc|wcid> [x y z]");
                        return;
                    }

                    uint wcid = 0;
                    var typeArg = parameters[1].ToLowerInvariant();
                    if (typeArg is "20" or "4000020") wcid = 4000020;
                    else if (typeArg is "40" or "4000021") wcid = 4000021;
                    else if (typeArg is "40hc" or "hc" or "4000022") wcid = 4000022;
                    else uint.TryParse(parameters[1], out wcid);

                    if (wcid == 0)
                    {
                        CommandHandlerHelper.WriteOutputInfo(session, "invalid container type (must be 20, 40, 40hc, or valid WCID)");
                        return;
                    }

                    Position spawnPos;
                    if (parameters.Length >= 5 &&
                        float.TryParse(parameters[2], out var sx) &&
                        float.TryParse(parameters[3], out var sy) &&
                        float.TryParse(parameters[4], out var sz))
                    {
                        spawnPos = Vehicle.ToPosition(sx, sy, sz, player.Location?.Rotation ?? Quaternion.Identity);
                    }
                    else
                    {
                        var heading = player.Location != null ? (float)VehicleManager.HeadingOf(player.Location.Rotation) : 0f;
                        var (px, py, pz) = Vehicle.ToGlobal(player.Location);
                        float fx = (float)px + (float)Math.Sin(heading) * 6.0f;
                        float fy = (float)py + (float)Math.Cos(heading) * 6.0f;
                        var groundZ = VehicleTerrain.Ground(fx, fy);
                        float fz = !double.IsNaN(groundZ) ? (float)groundZ : (float)pz;
                        spawnPos = Vehicle.ToPosition(fx, fy, fz, player.Location?.Rotation ?? Quaternion.Identity);
                    }

                    var c = Deployables.DeployableManager.SpawnDeployable(wcid, spawnPos, player) as Deployables.IsoContainerDeployable;
                    if (c != null)
                        CommandHandlerHelper.WriteOutputInfo(session, $"spawned ISO container {c.Name} (0x{c.Guid.Full:X8}) at {spawnPos.ToLOCString()}");
                    else
                        CommandHandlerHelper.WriteOutputInfo(session, $"failed to spawn container wcid {wcid}");
                    return;
                }

                case "preset":
                {
                    if (parameters.Length > 1 && parameters[1].Equals("fob20", StringComparison.OrdinalIgnoreCase))
                    {
                        var heading = player.Location != null ? (float)VehicleManager.HeadingOf(player.Location.Rotation) : 0f;
                        var (px, py, pz) = Vehicle.ToGlobal(player.Location);
                        float fx = (float)px + (float)Math.Sin(heading) * 6.0f;
                        float fy = (float)py + (float)Math.Cos(heading) * 6.0f;
                        var groundZ = VehicleTerrain.Ground(fx, fy);
                        float fz = !double.IsNaN(groundZ) ? (float)groundZ : (float)pz;
                        var spawnPos = Vehicle.ToPosition(fx, fy, fz, player.Location?.Rotation ?? Quaternion.Identity);

                        var c = Deployables.DeployableManager.SpawnDeployable(4000020, spawnPos, player) as Deployables.IsoContainerDeployable;
                        if (c == null)
                        {
                            CommandHandlerHelper.WriteOutputInfo(session, "failed to spawn 20ft container for fob20 preset");
                            return;
                        }

                        c.TryLoadWcid(0, 4000010, subSlot: 0, ignoreDoorState: true); // Flux Pod
                        c.TryLoadWcid(1, 4000011, subSlot: 0, ignoreDoorState: true); // Solar Panels
                        c.TryLoadWcid(2, 4000012, subSlot: 0, ignoreDoorState: true); // Power Generator
                        c.TryLoadWcid(3, 4000013, subSlot: 0, ignoreDoorState: true); // Battery Unit (subslot 0)
                        c.TryLoadWcid(3, 4000015, subSlot: 1, ignoreDoorState: true); // Ground Radar (subslot 1)
                        c.TryLoadWcid(4, 4000014, subSlot: 0, ignoreDoorState: true); // Missile Turret
                        c.TryLoadWcid(5, 4000016, subSlot: 0, ignoreDoorState: true); // Mortar Turret (subslot 0)
                        c.TryLoadWcid(5, 4000017, subSlot: 1, ignoreDoorState: true); // Laser Turret (subslot 1)
                        c.TryLoadWcid(6, 4000002, subSlot: 0, ignoreDoorState: true); // AN/TPS-1 Radar Station
                        c.BroadcastState();

                        CommandHandlerHelper.WriteOutputInfo(session, $"spawned 20ft ISO container 0x{c.Guid.Full:X8} with FOB-in-a-Box preset (9 units stowed across 7/10 bays).");
                        return;
                    }
                    if (parameters.Length > 1 && parameters[1].Equals("fob40", StringComparison.OrdinalIgnoreCase))
                    {
                        var heading = player.Location != null ? (float)VehicleManager.HeadingOf(player.Location.Rotation) : 0f;
                        var (px, py, pz) = Vehicle.ToGlobal(player.Location);
                        float fx = (float)px + (float)Math.Sin(heading) * 9.0f;
                        float fy = (float)py + (float)Math.Cos(heading) * 9.0f;
                        var groundZ = VehicleTerrain.Ground(fx, fy);
                        float fz = !double.IsNaN(groundZ) ? (float)groundZ : (float)pz;
                        var spawnPos = Vehicle.ToPosition(fx, fy, fz, player.Location?.Rotation ?? Quaternion.Identity);

                        var c = Deployables.DeployableManager.SpawnDeployable(4000021, spawnPos, player) as Deployables.IsoContainerDeployable;
                        if (c == null)
                        {
                            CommandHandlerHelper.WriteOutputInfo(session, "failed to spawn 40ft container for fob40 preset");
                            return;
                        }

                        c.TryLoadWcid(0, 4000010, subSlot: 0, ignoreDoorState: true);
                        c.TryLoadWcid(1, 4000011, subSlot: 0, ignoreDoorState: true);
                        c.TryLoadWcid(2, 4000012, subSlot: 0, ignoreDoorState: true);
                        c.TryLoadWcid(3, 4000013, subSlot: 0, ignoreDoorState: true);
                        c.TryLoadWcid(3, 4000015, subSlot: 1, ignoreDoorState: true);
                        c.TryLoadWcid(4, 4000014, subSlot: 0, ignoreDoorState: true);
                        c.TryLoadWcid(5, 4000016, subSlot: 0, ignoreDoorState: true);
                        c.TryLoadWcid(5, 4000017, subSlot: 1, ignoreDoorState: true);
                        c.TryLoadWcid(6, 4000002, subSlot: 0, ignoreDoorState: true);
                        c.BroadcastState();

                        CommandHandlerHelper.WriteOutputInfo(session, $"spawned 40ft ISO container 0x{c.Guid.Full:X8} with FOB loadout (9 units stowed across 7/21 bays).");
                        return;
                    }

                    CommandHandlerHelper.WriteOutputInfo(session, "usage: @container preset <fob20|fob40>");
                    return;
                }

                case "doors":
                {
                    if (parameters.Length < 2)
                    {
                        CommandHandlerHelper.WriteOutputInfo(session, "usage: @container doors <guid> [open|close|toggle]");
                        return;
                    }

                    uint guid;
                    if (parameters[1].StartsWith("0x", StringComparison.OrdinalIgnoreCase))
                        uint.TryParse(parameters[1].Substring(2), System.Globalization.NumberStyles.HexNumber, null, out guid);
                    else
                        uint.TryParse(parameters[1], out guid);

                    var c = Deployables.DeployableManager.GetDeployable(guid) as Deployables.IsoContainerDeployable;
                    if (c == null)
                    {
                        CommandHandlerHelper.WriteOutputInfo(session, $"container 0x{guid:X8} not found");
                        return;
                    }

                    var sub = parameters.Length > 2 ? parameters[2].ToLowerInvariant() : "toggle";
                    if (sub == "open") c.OpenDoors();
                    else if (sub == "close") c.CloseDoors();
                    else c.ToggleDoors();

                    c.BroadcastState();
                    CommandHandlerHelper.WriteOutputInfo(session, $"container 0x{guid:X8} doors transition -> {c.DoorState}");
                    return;
                }

                case "load":
                {
                    if (parameters.Length < 4)
                    {
                        CommandHandlerHelper.WriteOutputInfo(session, "usage: @container load <guid> <slot> <wcid> [subslot]");
                        return;
                    }

                    uint guid;
                    if (parameters[1].StartsWith("0x", StringComparison.OrdinalIgnoreCase))
                        uint.TryParse(parameters[1].Substring(2), System.Globalization.NumberStyles.HexNumber, null, out guid);
                    else
                        uint.TryParse(parameters[1], out guid);

                    if (!int.TryParse(parameters[2], out var slot) || !uint.TryParse(parameters[3], out var wcid))
                    {
                        CommandHandlerHelper.WriteOutputInfo(session, "invalid slot or wcid");
                        return;
                    }

                    byte subSlot = 0;
                    if (parameters.Length > 4) byte.TryParse(parameters[4], out subSlot);

                    var c = Deployables.DeployableManager.GetDeployable(guid) as Deployables.IsoContainerDeployable;
                    if (c == null)
                    {
                        CommandHandlerHelper.WriteOutputInfo(session, $"container 0x{guid:X8} not found");
                        return;
                    }

                    if (c.TryLoadWcid(slot, wcid, subSlot))
                    {
                        c.BroadcastState();
                        CommandHandlerHelper.WriteOutputInfo(session, $"loaded WCID {wcid} into container 0x{guid:X8} bay {slot} (subslot {subSlot})");
                    }
                    else
                    {
                        CommandHandlerHelper.WriteOutputInfo(session, $"failed to load WCID {wcid} into container 0x{guid:X8} bay {slot}");
                    }
                    return;
                }

                case "pack":
                {
                    if (parameters.Length < 3)
                    {
                        CommandHandlerHelper.WriteOutputInfo(session, "usage: @container pack <containerGuid> <deployableGuid>");
                        return;
                    }

                    uint cGuid, dGuid;
                    if (parameters[1].StartsWith("0x", StringComparison.OrdinalIgnoreCase))
                        uint.TryParse(parameters[1].Substring(2), System.Globalization.NumberStyles.HexNumber, null, out cGuid);
                    else
                        uint.TryParse(parameters[1], out cGuid);

                    if (parameters[2].StartsWith("0x", StringComparison.OrdinalIgnoreCase))
                        uint.TryParse(parameters[2].Substring(2), System.Globalization.NumberStyles.HexNumber, null, out dGuid);
                    else
                        uint.TryParse(parameters[2], out dGuid);

                    var c = Deployables.DeployableManager.GetDeployable(cGuid) as Deployables.IsoContainerDeployable;
                    if (c == null)
                    {
                        CommandHandlerHelper.WriteOutputInfo(session, $"container 0x{cGuid:X8} not found");
                        return;
                    }

                    if (c.TryPackDeployable(dGuid))
                    {
                        c.BroadcastState();
                        CommandHandlerHelper.WriteOutputInfo(session, $"packed deployable 0x{dGuid:X8} into container 0x{cGuid:X8}");
                    }
                    else
                    {
                        CommandHandlerHelper.WriteOutputInfo(session, $"failed to pack deployable 0x{dGuid:X8} into container 0x{cGuid:X8}");
                    }
                    return;
                }

                case "unpack":
                {
                    if (parameters.Length < 2)
                    {
                        CommandHandlerHelper.WriteOutputInfo(session, "usage: @container unpack <containerGuid> [slot|all]");
                        return;
                    }

                    uint cGuid;
                    if (parameters[1].StartsWith("0x", StringComparison.OrdinalIgnoreCase))
                        uint.TryParse(parameters[1].Substring(2), System.Globalization.NumberStyles.HexNumber, null, out cGuid);
                    else
                        uint.TryParse(parameters[1], out cGuid);

                    var c = Deployables.DeployableManager.GetDeployable(cGuid) as Deployables.IsoContainerDeployable;
                    if (c == null)
                    {
                        CommandHandlerHelper.WriteOutputInfo(session, $"container 0x{cGuid:X8} not found");
                        return;
                    }

                    if (parameters.Length > 2 && int.TryParse(parameters[2], out var slot))
                    {
                        sbyte subSlot = -1;
                        if (parameters.Length > 3 && sbyte.TryParse(parameters[3], out var parsedSub))
                            subSlot = parsedSub;

                        if (c.TryUnpackSlot(slot, out WorldObject spawned, subSlot))
                        {
                            c.BroadcastState();
                            CommandHandlerHelper.WriteOutputInfo(session, $"unpacked deployable (0x{spawned.Guid.Full:X8}) from slot {slot}{(subSlot >= 0 ? $" subslot {subSlot}" : "")}");
                        }
                        else
                        {
                            CommandHandlerHelper.WriteOutputInfo(session, $"failed to unpack slot {slot} from container 0x{cGuid:X8}");
                        }
                    }
                    else
                    {
                        var count = c.UnpackAll(out List<WorldObject> _);
                        c.BroadcastState();
                        CommandHandlerHelper.WriteOutputInfo(session, $"unpacked {count} deployables from container 0x{cGuid:X8}");
                    }
                    return;
                }

                case "stack":
                {
                    if (parameters.Length < 3)
                    {
                        CommandHandlerHelper.WriteOutputInfo(session, "usage: @container stack <lowerGuid> <upperGuid>");
                        return;
                    }

                    uint lowerGuid, upperGuid;
                    if (parameters[1].StartsWith("0x", StringComparison.OrdinalIgnoreCase))
                        uint.TryParse(parameters[1].Substring(2), System.Globalization.NumberStyles.HexNumber, null, out lowerGuid);
                    else
                        uint.TryParse(parameters[1], out lowerGuid);

                    if (parameters[2].StartsWith("0x", StringComparison.OrdinalIgnoreCase))
                        uint.TryParse(parameters[2].Substring(2), System.Globalization.NumberStyles.HexNumber, null, out upperGuid);
                    else
                        uint.TryParse(parameters[2], out upperGuid);

                    var lower = Deployables.DeployableManager.GetDeployable(lowerGuid) as Deployables.IsoContainerDeployable;
                    var upper = Deployables.DeployableManager.GetDeployable(upperGuid) as Deployables.IsoContainerDeployable;
                    if (lower == null || upper == null)
                    {
                        CommandHandlerHelper.WriteOutputInfo(session, "one or both containers not found");
                        return;
                    }

                    var stackZ = lower.Position.Z + lower.RoofZ;
                    upper.Location = Vehicle.ToPosition(lower.Position.X, lower.Position.Y, stackZ, lower.Location?.Rotation ?? Quaternion.Identity);
                    upper.BroadcastState();
                    CommandHandlerHelper.WriteOutputInfo(session, $"stacked container 0x{upperGuid:X8} atop 0x{lowerGuid:X8} (elevation +{lower.RoofZ:0.000}m)");
                    return;
                }

                case "list":
                {
                    var containers = Deployables.DeployableManager.GetAll().OfType<Deployables.IsoContainerDeployable>().ToList();
                    var sb = new System.Text.StringBuilder();
                    sb.AppendLine($"ISO Containers: {containers.Count} active");
                    foreach (var c in containers)
                    {
                        sb.AppendLine($"  0x{c.Guid.Full:X8} | {c.IsoType}/{c.IsoGroup} (WCID {c.Wcid}) | {c.IsoCode} | Doors: {c.DoorState} ({c.DoorProgress:P0}) | Bays: {c.OccupiedFullBayCount}/{c.MaxFullSlots} Full");
                    }
                    CommandHandlerHelper.WriteOutputInfo(session, sb.ToString().TrimEnd());
                    return;
                }

                case "despawn":
                {
                    if (parameters.Length > 1 && parameters[1].Equals("all", StringComparison.OrdinalIgnoreCase))
                    {
                        var all = Deployables.DeployableManager.GetAll().OfType<Deployables.IsoContainerDeployable>().ToList();
                        foreach (var container in all)
                            container.Destroy();
                        CommandHandlerHelper.WriteOutputInfo(session, $"despawned {all.Count} container(s)");
                        return;
                    }

                    if (parameters.Length < 2)
                    {
                        CommandHandlerHelper.WriteOutputInfo(session, "usage: @container despawn <guid|all>");
                        return;
                    }

                    uint guid;
                    if (parameters[1].StartsWith("0x", StringComparison.OrdinalIgnoreCase))
                        uint.TryParse(parameters[1].Substring(2), System.Globalization.NumberStyles.HexNumber, null, out guid);
                    else
                        uint.TryParse(parameters[1], out guid);

                    var c = Deployables.DeployableManager.GetDeployable(guid) as Deployables.IsoContainerDeployable;
                    if (c != null)
                    {
                        c.Destroy();
                        CommandHandlerHelper.WriteOutputInfo(session, $"despawned container 0x{guid:X8}");
                    }
                    else
                    {
                        CommandHandlerHelper.WriteOutputInfo(session, $"container 0x{guid:X8} not found");
                    }
                    return;
                }

                default:
                    CommandHandlerHelper.WriteOutputInfo(session, "usage: @container spawn | preset | doors | load | pack | unpack | stack | list | despawn");
                    return;
            }
        }

        static bool TryParseGuid(string s, out uint guid)
        {
            if (string.IsNullOrWhiteSpace(s)) { guid = 0; return false; }
            if (s.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
                return uint.TryParse(s.Substring(2), System.Globalization.NumberStyles.HexNumber, null, out guid);
            return uint.TryParse(s, out guid);
        }

        static double GlobalDistSq(Player player, double gx, double gy, double gz)
        {
            var (px, py, pz) = Vehicle.ToGlobal(player.Location);
            return (px - gx) * (px - gx) + (py - gy) * (py - gy) + (pz - gz) * (pz - gz);
        }

        public static Position ComputeTrailerSpawnPosition(Player player, uint wcid)
        {
            double heading = player.Location != null ? VehicleManager.HeadingOf(player.Location.Rotation) : 0.0;
            var (px, py, pz) = Vehicle.ToGlobal(player.Location);
            var nearbyTractor = VehicleManager.All
                .Where(v => !v.IsDestroyed && v.Profile.Locomotion == VehicleLocomotion.Ground && v.Profile.FifthWheelOffsetY != 0f && v.HitchedTrailerGuid == 0)
                .Select(v => (v, dSq: GlobalDistSq(player, v.State.X, v.State.Y, v.State.Z)))
                .Where(x => x.dSq <= 15.0 * 15.0)
                .OrderBy(x => x.dSq)
                .FirstOrDefault().v;

            double fx, fy;
            if (nearbyTractor != null)
            {
                heading = nearbyTractor.GroundState.Heading;
                var spec = TrailerKinematics.ResolveSpec(wcid);
                var fw = TrailerKinematics.ComputeFifthWheelPose(nearbyTractor.GroundState, nearbyTractor.Profile.FifthWheelOffsetY, nearbyTractor.Profile.FifthWheelOffsetZ);
                fx = fw.x - Math.Sin(heading) * (spec.KpY + 0.5);
                fy = fw.y - Math.Cos(heading) * (spec.KpY + 0.5);
            }
            else
            {
                fx = px + Math.Sin(heading) * 6.0;
                fy = py + Math.Cos(heading) * 6.0;
            }
            var refZ = nearbyTractor != null ? nearbyTractor.GroundState.Z : pz;
            var groundZ = VehicleManager.SampleTrailerTerrainZ(fx, fy, refZ);
            double fz = double.IsFinite(groundZ) ? groundZ : refZ;
            return Vehicle.ToPosition(fx, fy, fz, Vehicle.YawOnly(heading));
        }

        [CommandHandler("trailer", AccessLevel.Developer, CommandHandlerFlag.RequiresWorld, 1,
            "Articulated semi-trailer chassis & container hauling commands.",
            "spawn <20|40|sidelifter> [x y z]             - spawn 20ft (4000030), 40ft (4000031), or sidelifter (4000032)\n" +
            "hitch [trailerGuid] [vehicleGuid]            - hitch trailer to semi-tractor fifth wheel\n" +
            "unhitch [vehicleGuid]                        - unhitch trailer and lower landing gear\n" +
            "mount <containerGuid> [front|rear|center] [trailerGuid] - mount ISO container onto trailer deck\n" +
            "unmount [trailerGuid]                        - unmount container onto ground\n" +
            "twistlock [trailerGuid]                      - toggle trailer twistlocks\n" +
            "sidelift <offload|load|outriggers|retract|auto|cancel> [left|right] [trailerGuid] - operate sidelifter\n" +
            "preset <rig20|rig40|rig40hc|sidelifter20|sidelifter40|sidelifter40hc> - spawn complete coupled rig\n" +
            "list                                         - list active trailers\n" +
            "despawn [guid|all]                           - despawn trailer(s)")]
        public static void HandleTrailer(Session session, params string[] parameters)
        {
            var player = session.Player;
            if (parameters.Length == 0)
            {
                CommandHandlerHelper.WriteOutputInfo(session, "usage: @trailer spawn | hitch | unhitch | mount | unmount | twistlock | sidelift | preset | list | despawn");
                return;
            }

            switch (parameters[0].ToLowerInvariant())
            {
                case "spawn":
                {
                    if (parameters.Length < 2)
                    {
                        CommandHandlerHelper.WriteOutputInfo(session, "usage: @trailer spawn <20|40|sidelifter> [x y z]");
                        return;
                    }

                    uint wcid = 0;
                    var typeArg = parameters[1].ToLowerInvariant();
                    if (typeArg is "20" or "20ft" or "4000030") wcid = Deployables.SemiTrailerDeployable.WcidChassis20;
                    else if (typeArg is "40" or "40ft" or "4000031") wcid = Deployables.SemiTrailerDeployable.WcidChassis40;
                    else if (typeArg is "sidelifter" or "sl" or "4000032") wcid = Deployables.SemiTrailerDeployable.WcidSidelifter40;
                    else uint.TryParse(parameters[1], out wcid);

                    if (wcid != Deployables.SemiTrailerDeployable.WcidChassis20 &&
                        wcid != Deployables.SemiTrailerDeployable.WcidChassis40 &&
                        wcid != Deployables.SemiTrailerDeployable.WcidSidelifter40)
                    {
                        CommandHandlerHelper.WriteOutputInfo(session, "invalid trailer type (must be 20, 40, sidelifter, 4000030, 4000031, or 4000032)");
                        return;
                    }

                    Position spawnPos;
                    if (parameters.Length >= 5 &&
                        float.TryParse(parameters[2], out var sx) &&
                        float.TryParse(parameters[3], out var sy) &&
                        float.TryParse(parameters[4], out var sz))
                    {
                        double heading = player.Location != null ? VehicleManager.HeadingOf(player.Location.Rotation) : 0.0;
                        spawnPos = Vehicle.ToPosition(sx, sy, sz, Vehicle.YawOnly(heading));
                    }
                    else
                    {
                        spawnPos = ComputeTrailerSpawnPosition(player, wcid);
                    }

                    var t = Deployables.DeployableManager.SpawnDeployable(wcid, spawnPos, player) as Deployables.SemiTrailerDeployable;
                    if (t != null)
                        CommandHandlerHelper.WriteOutputInfo(session, $"spawned trailer {t.Name} (0x{t.Guid.Full:X8}) at {spawnPos.ToLOCString()}");
                    else
                        CommandHandlerHelper.WriteOutputInfo(session, $"failed to spawn trailer wcid {wcid}");
                    return;
                }

                case "hitch":
                {
                    Deployables.SemiTrailerDeployable trailer = null;
                    Vehicle tractor = null;

                    if (parameters.Length > 1 && TryParseGuid(parameters[1], out var tGuid))
                        trailer = Deployables.DeployableManager.GetDeployable(tGuid) as Deployables.SemiTrailerDeployable;
                    if (parameters.Length > 2 && TryParseGuid(parameters[2], out var vGuid))
                        tractor = VehicleManager.Get(vGuid);

                    tractor ??= VehicleManager.VehicleOf(player) ?? VehicleManager.All
                        .Where(v => !v.IsDestroyed && v.Profile.Locomotion == VehicleLocomotion.Ground && v.Profile.FifthWheelOffsetY != 0f && v.HitchedTrailerGuid == 0)
                        .OrderBy(v => GlobalDistSq(player, v.State.X, v.State.Y, v.State.Z))
                        .FirstOrDefault();

                    if (trailer == null && tractor != null)
                    {
                        var fw = TrailerKinematics.ComputeFifthWheelPose(tractor.GroundState, tractor.Profile.FifthWheelOffsetY, tractor.Profile.FifthWheelOffsetZ);
                        trailer = Deployables.DeployableManager.GetAll().OfType<Deployables.SemiTrailerDeployable>()
                            .Where(t => !t.IsDestroyed && t.IsActive && !t.IsPacked && t.CoupledTractorGuid == 0)
                            .OrderBy(t =>
                            {
                                var kp = t.GetKingpinGlobalPose();
                                return (fw.x - kp.x) * (fw.x - kp.x) + (fw.y - kp.y) * (fw.y - kp.y) + (fw.z - kp.z) * (fw.z - kp.z);
                            })
                            .FirstOrDefault();
                    }

                    if (tractor == null || trailer == null)
                    {
                        CommandHandlerHelper.WriteOutputInfo(session, "no eligible semi-tractor or unhitched trailer found");
                        return;
                    }

                    if (VehicleManager.TryHitchTrailer(tractor, trailer, player, out var err))
                        CommandHandlerHelper.WriteOutputInfo(session, $"hitched trailer 0x{trailer.Guid.Full:X8} to tractor 0x{tractor.Guid.Full:X8}");
                    else
                        CommandHandlerHelper.WriteOutputInfo(session, $"hitch failed: {err}");
                    return;
                }

                case "unhitch":
                {
                    Vehicle tractor = null;
                    if (parameters.Length > 1 && TryParseGuid(parameters[1], out var vGuid))
                        tractor = VehicleManager.Get(vGuid);

                    tractor ??= VehicleManager.VehicleOf(player) ?? VehicleManager.All
                        .Where(v => !v.IsDestroyed && v.HitchedTrailerGuid != 0)
                        .OrderBy(v => GlobalDistSq(player, v.State.X, v.State.Y, v.State.Z))
                        .FirstOrDefault();

                    if (tractor == null || tractor.HitchedTrailerGuid == 0)
                    {
                        CommandHandlerHelper.WriteOutputInfo(session, "no coupled tractor found");
                        return;
                    }

                    var tGuid = tractor.HitchedTrailerGuid;
                    var trailer = Deployables.DeployableManager.GetDeployable(tGuid) as Deployables.SemiTrailerDeployable;
                    if (trailer != null && trailer.IsSidelifter && trailer.SideliftPhase != SideliftPhase.Idle)
                    {
                        CommandHandlerHelper.WriteOutputInfo(session, "ISO 3874: Complete or retract sidelifter before unhitching.");
                        return;
                    }
                    VehicleManager.UnhitchTrailer(tractor, trailer, player, broadcastEvents: true);
                    CommandHandlerHelper.WriteOutputInfo(session, $"unhitched trailer 0x{tGuid:X8} from tractor 0x{tractor.Guid.Full:X8}");
                    return;
                }

                case "mount":
                {
                    if (parameters.Length < 2 || !TryParseGuid(parameters[1], out var cGuid))
                    {
                        CommandHandlerHelper.WriteOutputInfo(session, "usage: @trailer mount <containerGuid> [front|rear|center] [trailerGuid]");
                        return;
                    }

                    var container = Deployables.DeployableManager.GetDeployable(cGuid) as Deployables.IsoContainerDeployable;
                    if (container == null)
                    {
                        CommandHandlerHelper.WriteOutputInfo(session, $"container 0x{cGuid:X8} not found");
                        return;
                    }

                    byte slot = 0;
                    bool explicitCenter = false;
                    int trailerArgIdx = 2;
                    if (parameters.Length > 2)
                    {
                        var slotArg = parameters[2].ToLowerInvariant();
                        if (slotArg is "front" or "1") { slot = 1; trailerArgIdx = 3; }
                        else if (slotArg is "rear" or "2") { slot = 2; trailerArgIdx = 3; }
                        else if (slotArg is "center" or "0") { slot = 0; explicitCenter = true; trailerArgIdx = 3; }
                    }

                    Deployables.SemiTrailerDeployable trailer = null;
                    if (parameters.Length > trailerArgIdx && TryParseGuid(parameters[trailerArgIdx], out var tGuid))
                        trailer = Deployables.DeployableManager.GetDeployable(tGuid) as Deployables.SemiTrailerDeployable;

                    trailer ??= Deployables.DeployableManager.GetAll().OfType<Deployables.SemiTrailerDeployable>()
                        .Where(t => !t.IsDestroyed && t.IsActive && !t.IsPacked)
                        .OrderBy(t =>
                        {
                            var (tx, ty, tz) = t.GetGlobalPose();
                            return GlobalDistSq(player, tx, ty, tz);
                        })
                        .FirstOrDefault();

                    if (trailer == null)
                    {
                        CommandHandlerHelper.WriteOutputInfo(session, "no trailer found");
                        return;
                    }

                    if (trailer.TryMountContainer(container, slot, out var err, explicitCenter))
                    {
                        var tractor = trailer.CoupledTractorGuid != 0 ? VehicleManager.Get(trailer.CoupledTractorGuid) : null;
                        VehicleManager.MoveAuxWorldObject(container, container.Location, tractor);
                        if (tractor != null)
                        {
                            tractor.TrailerFlags = trailer.ComputeTrailerFlags();
                            tractor.GroundState.TowMassMul = TrailerKinematics.TowMassLoaded;
                            tractor.PilotStateAcc = 1.0;
                            tractor.ObserverStateAcc = 1.0;
                        }
                        CommandHandlerHelper.WriteOutputInfo(session, $"mounted container 0x{cGuid:X8} onto trailer 0x{trailer.Guid.Full:X8} (slot {slot})");
                    }
                    else
                    {
                        CommandHandlerHelper.WriteOutputInfo(session, $"mount failed: {err}");
                    }
                    return;
                }

                case "unmount":
                {
                    Deployables.SemiTrailerDeployable trailer = null;
                    if (parameters.Length > 1 && TryParseGuid(parameters[1], out var tGuid))
                        trailer = Deployables.DeployableManager.GetDeployable(tGuid) as Deployables.SemiTrailerDeployable;

                    trailer ??= Deployables.DeployableManager.GetAll().OfType<Deployables.SemiTrailerDeployable>()
                        .Where(t => !t.IsDestroyed && t.MountedContainerGuid != 0)
                        .OrderBy(t =>
                        {
                            var (tx, ty, tz) = t.GetGlobalPose();
                            return GlobalDistSq(player, tx, ty, tz);
                        })
                        .FirstOrDefault();

                    if (trailer == null)
                    {
                        CommandHandlerHelper.WriteOutputInfo(session, "no trailer with mounted container found");
                        return;
                    }

                    var cGuid = trailer.MountedContainerGuid;
                    var container = Deployables.DeployableManager.GetDeployable(cGuid) as Deployables.IsoContainerDeployable;
                    if (trailer.UnmountContainer(out var err, snapToGround: true))
                    {
                        var tractor = trailer.CoupledTractorGuid != 0 ? VehicleManager.Get(trailer.CoupledTractorGuid) : null;
                        if (container != null && !container.IsDestroyed)
                            VehicleManager.MoveAuxWorldObject(container, container.Location, tractor);
                        if (tractor != null)
                        {
                            tractor.TrailerFlags = trailer.ComputeTrailerFlags();
                            tractor.GroundState.TowMassMul = TrailerKinematics.TowMassEmptyChassis;
                            tractor.PilotStateAcc = 1.0;
                            tractor.ObserverStateAcc = 1.0;
                        }
                        CommandHandlerHelper.WriteOutputInfo(session, $"unmounted container 0x{cGuid:X8} from trailer 0x{trailer.Guid.Full:X8}");
                    }
                    else
                    {
                        CommandHandlerHelper.WriteOutputInfo(session, $"unmount failed: {err}");
                    }
                    return;
                }

                case "twistlock":
                {
                    Deployables.SemiTrailerDeployable trailer = null;
                    if (parameters.Length > 1 && TryParseGuid(parameters[1], out var tGuid))
                        trailer = Deployables.DeployableManager.GetDeployable(tGuid) as Deployables.SemiTrailerDeployable;

                    trailer ??= Deployables.DeployableManager.GetAll().OfType<Deployables.SemiTrailerDeployable>()
                        .Where(t => !t.IsDestroyed && t.IsActive && !t.IsPacked)
                        .OrderBy(t =>
                        {
                            var (tx, ty, tz) = t.GetGlobalPose();
                            return GlobalDistSq(player, tx, ty, tz);
                        })
                        .FirstOrDefault();

                    if (trailer == null)
                    {
                        CommandHandlerHelper.WriteOutputInfo(session, "no trailer found");
                        return;
                    }

                    var act = new VehicleTrailerAction
                    {
                        TrailerGuid = trailer.Guid.Full,
                        VehicleGuid = trailer.CoupledTractorGuid,
                        Action = (byte)TrailerActionKind.ToggleTwistlock,
                    };
                    if (VehicleManager.HandleTrailerActionInternal(player, act, bypassCapCheck: true, out var err))
                        CommandHandlerHelper.WriteOutputInfo(session, $"trailer 0x{trailer.Guid.Full:X8} twistlocks -> {(trailer.TwistlockLocked ? "LOCKED" : "UNLOCKED")}");
                    else
                        CommandHandlerHelper.WriteOutputInfo(session, $"twistlock failed: {err}");
                    return;
                }

                case "sidelift":
                {
                    if (parameters.Length < 2)
                    {
                        CommandHandlerHelper.WriteOutputInfo(session, "usage: @trailer sidelift <offload|load|outriggers|retract|auto|cancel> [left|right] [trailerGuid]");
                        return;
                    }

                    var mode = parameters[1].ToLowerInvariant();
                    ushort flags = 0x02; // auto-detect side if omitted
                    uint explicitTrailerGuid = 0;
                    for (int i = 2; i < parameters.Length; i++)
                    {
                        var arg = parameters[i].ToLowerInvariant();
                        if (arg is "left" or "l" or "-1") flags = 0x01;
                        else if (arg is "right" or "r" or "+1" or "1") flags = 0x00;
                        else if (TryParseGuid(parameters[i], out var g)) explicitTrailerGuid = g;
                    }

                    var (px, py, pz) = Vehicle.ToGlobal(player.Location);
                    var trailer = explicitTrailerGuid != 0
                        ? Deployables.DeployableManager.GetDeployable(explicitTrailerGuid) as Deployables.SemiTrailerDeployable
                        : Deployables.DeployableManager.FindNearbyGlobal<Deployables.SemiTrailerDeployable>(new Vector3((float)px, (float)py, (float)pz), 25.0f);

                    if (trailer == null)
                    {
                        CommandHandlerHelper.WriteOutputInfo(session, "no sidelifter trailer found nearby");
                        return;
                    }

                    TrailerActionKind actionKind = mode switch
                    {
                        "offload" => TrailerActionKind.SideliftOffload,
                        "load" => TrailerActionKind.SideliftLoad,
                        "outriggers" or "deploy" => TrailerActionKind.DeployOutriggers,
                        "retract" => TrailerActionKind.RetractOutriggers,
                        "autooffload" => TrailerActionKind.AutoOffload,
                        "autoload" => TrailerActionKind.AutoLoad,
                        "auto" => trailer.MountedContainerGuid != 0 ? TrailerActionKind.AutoOffload : TrailerActionKind.AutoLoad,
                        "cancel" => TrailerActionKind.CancelSidelift,
                        _ => TrailerActionKind.None,
                    };

                    if (actionKind == TrailerActionKind.None)
                    {
                        CommandHandlerHelper.WriteOutputInfo(session, "usage: @trailer sidelift <offload|load|outriggers|retract|auto|cancel> [left|right] [trailerGuid]");
                        return;
                    }

                    var act = new VehicleTrailerAction
                    {
                        TrailerGuid = trailer.Guid.Full,
                        VehicleGuid = trailer.CoupledTractorGuid,
                        Action = (byte)actionKind,
                        Flags = flags,
                    };
                    if (VehicleManager.HandleTrailerActionInternal(player, act, bypassCapCheck: true, out var err))
                        CommandHandlerHelper.WriteOutputInfo(session, $"sidelifter 0x{trailer.Guid.Full:X8} {actionKind} started (phase: {trailer.SideliftPhase})");
                    else
                        CommandHandlerHelper.WriteOutputInfo(session, $"sidelift failed: {err}");
                    return;
                }

                case "preset":
                {
                    var presetName = parameters.Length > 1 ? parameters[1].ToLowerInvariant() : "rig40hc";
                    bool isSidelifterPreset = presetName is "sidelifter20" or "sidelifter40" or "sidelifter40hc";
                    if (!isSidelifterPreset && presetName is not ("rig20" or "rig40" or "rig40hc"))
                    {
                        CommandHandlerHelper.WriteOutputInfo(session, "usage: @trailer preset <rig20|rig40|rig40hc|sidelifter20|sidelifter40|sidelifter40hc>");
                        return;
                    }

                    byte liveryId = (presetName == "rig20" || presetName == "sidelifter20") ? (byte)1 : (byte)0;
                    uint trailerWcid = isSidelifterPreset
                        ? Deployables.SemiTrailerDeployable.WcidSidelifter40
                        : (presetName == "rig20"
                            ? Deployables.SemiTrailerDeployable.WcidChassis20
                            : Deployables.SemiTrailerDeployable.WcidChassis40);
                    uint containerWcid = presetName switch
                    {
                        "rig20" or "sidelifter20" => Deployables.IsoContainerDeployable.Wcid20ft,
                        "rig40" or "sidelifter40" => Deployables.IsoContainerDeployable.Wcid40ft,
                        _ => Deployables.IsoContainerDeployable.Wcid40ftHC,
                    };

                    var profile = VehicleProfile.Semi379(liveryId);
                    var tractor = VehicleManager.Spawn(player, profile, out var spawnErr, spawnDist: 14.0);
                    if (tractor == null)
                    {
                        CommandHandlerHelper.WriteOutputInfo(session, $"preset spawn failed: {spawnErr}");
                        return;
                    }

                    var h = tractor.GroundState.Heading;
                    var spec = TrailerKinematics.ResolveSpec(trailerWcid);
                    var fw = TrailerKinematics.ComputeFifthWheelPose(tractor.GroundState, profile.FifthWheelOffsetY, profile.FifthWheelOffsetZ);
                    var trX = fw.x - Math.Sin(h) * spec.KpY;
                    var trY = fw.y - Math.Cos(h) * spec.KpY;
                    var trZ = fw.z - spec.KingpinZ;
                    var trPos = Vehicle.ToPosition(trX, trY, trZ, Vehicle.YawOnly(h));

                    var trailer = Deployables.DeployableManager.SpawnDeployable(trailerWcid, trPos, player, tractor) as Deployables.SemiTrailerDeployable;
                    if (trailer == null)
                    {
                        CommandHandlerHelper.WriteOutputInfo(session, "preset failed to spawn trailer chassis");
                        return;
                    }
                    trailer.SetWorldPose(trX, trY, trZ, h, 0.0, 0.0);

                    var cPos = Vehicle.ToPosition(trX, trY, trZ + spec.DeckZ, Vehicle.YawOnly(h));
                    var container = Deployables.DeployableManager.SpawnDeployable(containerWcid, cPos, player, tractor) as Deployables.IsoContainerDeployable;
                    if (container == null)
                    {
                        CommandHandlerHelper.WriteOutputInfo(session, "preset failed to spawn ISO container");
                        return;
                    }
                    if (presetName is "rig40hc" or "sidelifter40hc")
                        container.LiveryId = 1; // Maritime Blue

                    if (isSidelifterPreset)
                    {
                        container.TryLoadWcid(0, 4000010, subSlot: 0, ignoreDoorState: true); // Flux Pod
                        container.TryLoadWcid(1, 4000011, subSlot: 0, ignoreDoorState: true); // Solar Panels
                        container.TryLoadWcid(2, 4000012, subSlot: 0, ignoreDoorState: true); // Power Generator
                        container.TryLoadWcid(3, 4000013, subSlot: 0, ignoreDoorState: true); // Battery Unit
                        container.TryLoadWcid(3, 4000015, subSlot: 1, ignoreDoorState: true); // Ground Radar
                        container.TryLoadWcid(4, 4000014, subSlot: 0, ignoreDoorState: true); // Missile Turret
                        container.TryLoadWcid(5, 4000016, subSlot: 0, ignoreDoorState: true); // Mortar Turret
                        container.TryLoadWcid(5, 4000017, subSlot: 1, ignoreDoorState: true); // Laser Turret
                        container.TryLoadWcid(6, 4000002, subSlot: 0, ignoreDoorState: true); // Air Radar
                    }

                    trailer.TryMountContainer(container, 0, out _);
                    VehicleManager.TryHitchTrailer(tractor, trailer, player, out _);

                    string jackNote = "";
                    if (isSidelifterPreset)
                    {
                        var jackPos = Vehicle.ToPosition(trX, trY, trZ, Vehicle.YawOnly(h));
                        var jack = Deployables.DeployableManager.SpawnDeployable(Deployables.PalletJackDeployable.WcidPalletJack, jackPos, player, tractor) as Deployables.PalletJackDeployable;
                        if (jack != null && trailer.TryStowPalletJack(jack, out _))
                            jackNote = $" + stowed pallet jack 0x{jack.Guid.Full:X8}";
                    }

                    CommandHandlerHelper.WriteOutputInfo(session,
                        $"spawned {presetName}: tractor 0x{tractor.Guid.Full:X8} + trailer 0x{trailer.Guid.Full:X8} + container 0x{container.Guid.Full:X8}{jackNote}");
                    return;
                }

                case "list":
                {
                    var trailers = Deployables.DeployableManager.GetAll().OfType<Deployables.SemiTrailerDeployable>().ToList();
                    var sb = new System.Text.StringBuilder();
                    sb.AppendLine($"Semi-Trailers: {trailers.Count} active");
                    foreach (var t in trailers)
                    {
                        sb.AppendLine($"  0x{t.Guid.Full:X8} | {t.Kind} (WCID {t.Wcid}) | Tractor: 0x{t.CoupledTractorGuid:X8} | Container: 0x{t.MountedContainerGuid:X8} | Twistlock: {(t.TwistlockLocked ? "LOCKED" : "OPEN")} | Gear: {(t.LandingGearRetracted ? "UP" : "DOWN")}");
                    }
                    CommandHandlerHelper.WriteOutputInfo(session, sb.ToString().TrimEnd());
                    return;
                }

                case "despawn":
                {
                    if (parameters.Length > 1 && parameters[1].Equals("all", StringComparison.OrdinalIgnoreCase))
                    {
                        var all = Deployables.DeployableManager.GetAll().OfType<Deployables.SemiTrailerDeployable>().ToList();
                        foreach (var tr in all)
                            tr.Destroy();
                        CommandHandlerHelper.WriteOutputInfo(session, $"despawned {all.Count} trailer(s)");
                        return;
                    }

                    if (parameters.Length < 2 || !TryParseGuid(parameters[1], out var guid))
                    {
                        CommandHandlerHelper.WriteOutputInfo(session, "usage: @trailer despawn <guid|all>");
                        return;
                    }

                    var target = Deployables.DeployableManager.GetDeployable(guid) as Deployables.SemiTrailerDeployable;
                    if (target != null)
                    {
                        target.Destroy();
                        CommandHandlerHelper.WriteOutputInfo(session, $"despawned trailer 0x{guid:X8}");
                    }
                    else
                    {
                        CommandHandlerHelper.WriteOutputInfo(session, $"trailer 0x{guid:X8} not found");
                    }
                    return;
                }

                default:
                    CommandHandlerHelper.WriteOutputInfo(session, "usage: @trailer spawn | hitch | unhitch | mount | unmount | twistlock | sidelift | preset | list | despawn");
                    return;
            }
        }

        [CommandHandler("palletjack", AccessLevel.Developer, CommandHandlerFlag.RequiresWorld, 1,
            "ISO 3691-5 walk-behind pallet jack administration.",
            "spawn [x y z]                      - spawn pallet jack 2.5m ahead\n" +
            "stow [jackGuid] [trailerGuid]      - stow pallet jack onto sidelifter under-frame rack\n" +
            "unstow [trailerGuid] [left|right]  - deploy stowed pallet jack from sidelifter rack\n" +
            "list                               - list active pallet jacks\n" +
            "despawn [guid|all]                 - despawn pallet jack(s)")]
        public static void HandlePalletJack(Session session, params string[] parameters)
        {
            var player = session.Player;
            if (parameters.Length == 0)
            {
                CommandHandlerHelper.WriteOutputInfo(session, "usage: @palletjack spawn | stow | unstow | list | despawn");
                return;
            }

            switch (parameters[0].ToLowerInvariant())
            {
                case "spawn":
                {
                    Position spawnPos;
                    double heading = player.Location != null ? VehicleManager.HeadingOf(player.Location.Rotation) : 0.0;
                    if (parameters.Length >= 4 &&
                        float.TryParse(parameters[1], out var sx) &&
                        float.TryParse(parameters[2], out var sy) &&
                        float.TryParse(parameters[3], out var sz))
                    {
                        spawnPos = Vehicle.ToPosition(sx, sy, sz, Vehicle.YawOnly(heading));
                    }
                    else
                    {
                        var (px, py, pz) = Vehicle.ToGlobal(player.Location);
                        double fx = px + Math.Sin(heading) * 2.5;
                        double fy = py + Math.Cos(heading) * 2.5;
                        double gz = VehicleManager.SampleTrailerTerrainZ(fx, fy, pz);
                        double fz = double.IsFinite(gz) ? gz : pz;
                        spawnPos = Vehicle.ToPosition(fx, fy, fz, Vehicle.YawOnly(heading));
                    }

                    var jack = Deployables.DeployableManager.SpawnDeployable(Deployables.PalletJackDeployable.WcidPalletJack, spawnPos, player) as Deployables.PalletJackDeployable;
                    if (jack != null)
                        CommandHandlerHelper.WriteOutputInfo(session, $"spawned pallet jack 0x{jack.Guid.Full:X8} at {spawnPos.ToLOCString()}");
                    else
                        CommandHandlerHelper.WriteOutputInfo(session, "failed to spawn pallet jack");
                    return;
                }

                case "stow":
                {
                    var (px, py, pz) = Vehicle.ToGlobal(player.Location);
                    var pVec = new Vector3((float)px, (float)py, (float)pz);
                    Deployables.PalletJackDeployable jack = null;
                    Deployables.SemiTrailerDeployable trailer = null;

                    if (parameters.Length > 1 && TryParseGuid(parameters[1], out var jGuid))
                        jack = Deployables.DeployableManager.GetDeployable(jGuid) as Deployables.PalletJackDeployable;
                    if (parameters.Length > 2 && TryParseGuid(parameters[2], out var tGuid))
                        trailer = Deployables.DeployableManager.GetDeployable(tGuid) as Deployables.SemiTrailerDeployable;

                    jack ??= Deployables.DeployableManager.FindNearbyGlobal<Deployables.PalletJackDeployable>(pVec, 15.0f);
                    trailer ??= Deployables.DeployableManager.FindNearbyGlobal<Deployables.SemiTrailerDeployable>(pVec, 20.0f);

                    if (jack == null || trailer == null)
                    {
                        CommandHandlerHelper.WriteOutputInfo(session, "pallet jack or sidelifter trailer not found nearby");
                        return;
                    }

                    if (trailer.TryStowPalletJack(jack, out var err))
                        CommandHandlerHelper.WriteOutputInfo(session, $"stowed pallet jack 0x{jack.Guid.Full:X8} on sidelifter 0x{trailer.Guid.Full:X8}");
                    else
                        CommandHandlerHelper.WriteOutputInfo(session, $"stow failed: {err}");
                    return;
                }

                case "unstow":
                {
                    var (px, py, pz) = Vehicle.ToGlobal(player.Location);
                    var pVec = new Vector3((float)px, (float)py, (float)pz);
                    Deployables.SemiTrailerDeployable trailer = null;
                    sbyte side = 1;
                    for (int i = 1; i < parameters.Length; i++)
                    {
                        var arg = parameters[i].ToLowerInvariant();
                        if (arg is "left" or "l") side = -1;
                        else if (arg is "right" or "r") side = 1;
                        else if (TryParseGuid(parameters[i], out var tGuid))
                            trailer = Deployables.DeployableManager.GetDeployable(tGuid) as Deployables.SemiTrailerDeployable;
                    }

                    trailer ??= Deployables.DeployableManager.FindNearbyGlobal<Deployables.SemiTrailerDeployable>(pVec, 20.0f);
                    if (trailer == null)
                    {
                        CommandHandlerHelper.WriteOutputInfo(session, "sidelifter trailer not found nearby");
                        return;
                    }

                    if (trailer.TryDeployPalletJack(player, out var jack, out var err, side))
                        CommandHandlerHelper.WriteOutputInfo(session, $"deployed pallet jack 0x{jack.Guid.Full:X8} from sidelifter 0x{trailer.Guid.Full:X8}");
                    else
                        CommandHandlerHelper.WriteOutputInfo(session, $"unstow failed: {err}");
                    return;
                }

                case "list":
                {
                    var jacks = Deployables.DeployableManager.GetAll().OfType<Deployables.PalletJackDeployable>().ToList();
                    var sb = new System.Text.StringBuilder();
                    sb.AppendLine($"Pallet Jacks: {jacks.Count}");
                    foreach (var j in jacks)
                    {
                        sb.AppendLine($"  0x{j.Guid.Full:X8} | Op: 0x{j.OperatorPlayerGuid:X8} | StowedOn: 0x{j.StowedOnTrailerGuid:X8} | Cargo: {j.CarriedWcid} ({j.CarriedPalletSize}) | Forks: {j.ForkHeightM:0.000}m");
                    }
                    CommandHandlerHelper.WriteOutputInfo(session, sb.ToString().TrimEnd());
                    return;
                }

                case "despawn":
                {
                    if (parameters.Length > 1 && parameters[1].Equals("all", StringComparison.OrdinalIgnoreCase))
                    {
                        var all = Deployables.DeployableManager.GetAll().OfType<Deployables.PalletJackDeployable>().ToList();
                        foreach (var j in all)
                            j.Destroy();
                        CommandHandlerHelper.WriteOutputInfo(session, $"despawned {all.Count} pallet jack(s)");
                        return;
                    }

                    if (parameters.Length < 2 || !TryParseGuid(parameters[1], out var guid))
                    {
                        CommandHandlerHelper.WriteOutputInfo(session, "usage: @palletjack despawn <guid|all>");
                        return;
                    }

                    var target = Deployables.DeployableManager.GetDeployable(guid) as Deployables.PalletJackDeployable;
                    if (target != null)
                    {
                        target.Destroy();
                        CommandHandlerHelper.WriteOutputInfo(session, $"despawned pallet jack 0x{guid:X8}");
                    }
                    else
                    {
                        CommandHandlerHelper.WriteOutputInfo(session, $"pallet jack 0x{guid:X8} not found");
                    }
                    return;
                }

                default:
                    CommandHandlerHelper.WriteOutputInfo(session, "usage: @palletjack spawn | stow | unstow | list | despawn");
                    return;
            }
        }
    }
}
