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
            "spawn [profile]   - park a vehicle (default hellcat-demo, jeep-mb) on open ground 6 m in front of you\n" +
            "despawn [all]     - remove the nearest vehicle (or all)\n" +
            "list              - list vehicles\n" +
            "terrain           - the vehicle terrain sampler's height under you (parity check vs the client)\n" +
            "board [seat]      - (debug) seat yourself in the nearest vehicle (seat 0..3 or first open seat)\n" +
            "rearm [all]       - fill the guns, lightning rails and bomb stations of the nearest vehicle (or all) now\n" +
            "infammo [on|off]  - infinite vehicle ammo cheat (server-wide; no argument = show the current state)")]
        public static void HandleVehicle(Session session, params string[] parameters)
        {
            var player = session.Player;
            switch (parameters[0].ToLowerInvariant())
            {
                case "spawn":
                {
                    var key = parameters.Length > 1 ? parameters[1] : "hellcat-demo";
                    var profile = VehicleProfile.ByKey(key);
                    if (profile == null)
                    {
                        CommandHandlerHelper.WriteOutputInfo(session, $"unknown vehicle profile '{key}' (known: hellcat-demo, jeep-mb, willys-mb)");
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
                    CommandHandlerHelper.WriteOutputInfo(session, "usage: @vehicle spawn [profile] | despawn [all] | list | terrain | board [seat] | rearm [all] | infammo [on|off]");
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
                    var grids = Deployables.DeployableManager.GetAllGrids();
                    var sb = new System.Text.StringBuilder();
                    sb.AppendLine($"Deployables: {all.Count} active, MicroGrids: {grids.Count}");
                    foreach (var d in all)
                    {
                        sb.AppendLine($"  0x{d.Guid.Full:X8} | {d.Kind} (WCID {d.Wcid}) | Pallet: {d.Pallet} | Power: {d.PowerWatts:0}W | Stored: {d.EnergyStoredJoules:0}J | Fuel: {d.FuelRemaining:0}s | Ammo: {d.AmmoRemaining} | Grid: {(d.Grid != null ? "connected" : "none")}");
                    }
                    CommandHandlerHelper.WriteOutputInfo(session, sb.ToString().TrimEnd());
                    return;
                }
                case "despawn":
                {
                    if (parameters.Length > 1 && parameters[1].Equals("all", StringComparison.OrdinalIgnoreCase))
                    {
                        var all = Deployables.DeployableManager.GetAll().ToList();
                        foreach (var d in all)
                            d.Destroy();
                        CommandHandlerHelper.WriteOutputInfo(session, $"despawned {all.Count} deployable(s)");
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

                    var target = Deployables.DeployableManager.GetDeployable(dGuid);
                    if (target != null)
                    {
                        target.Destroy();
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
    }
}
