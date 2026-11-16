using System;
using System.Linq;

using ACE.Entity;
using ACE.Entity.Enum;
using ACE.Server.Command;
using ACE.Server.Command.Handlers;
using ACE.Server.Entity.Actions;
using ACE.Server.Factories;
using ACE.Server.Managers;
using ACE.Server.Network;

namespace ACE.Server.Vehicles
{
    /// <summary>Admin commands for the vehicles demo (DESIGN.md §4.1, §4.10).</summary>
    public static class VehicleCommands
    {
        [CommandHandler("vehicle", AccessLevel.Developer, CommandHandlerFlag.RequiresWorld, 1,
            "holtburger vehicles demo.",
            "spawn [profile]   - park a vehicle (default hellcat-demo) on open ground 6 m in front of you\n" +
            "despawn [all]     - remove the nearest vehicle (or all)\n" +
            "list              - list vehicles\n" +
            "terrain           - the vehicle terrain sampler's height under you (parity check vs the client)\n" +
            "board             - (debug) seat yourself in the nearest vehicle regardless of capability\n" +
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
                        CommandHandlerHelper.WriteOutputInfo(session, $"unknown vehicle profile '{key}' (known: hellcat-demo)");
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
                    var nearest = VehicleManager.All.OrderBy(v => v.Location.DistanceTo(player.Location)).FirstOrDefault();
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
                    var nearest = VehicleManager.All.OrderBy(v => v.Location.DistanceTo(player.Location)).FirstOrDefault();
                    if (nearest == null)
                    {
                        CommandHandlerHelper.WriteOutputInfo(session, "no vehicles");
                        return;
                    }
                    var caps = session.VehicleCapabilities;
                    session.VehicleCapabilities |= VehicleWire.CapPilot;
                    VehicleManager.HandleBoard(session, new VehicleBoard { Vehicle = nearest.Guid.Full, Seat = 0 });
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
                    CommandHandlerHelper.WriteOutputInfo(session, "usage: @vehicle spawn [profile] | despawn [all] | list | terrain | board | rearm [all] | infammo [on|off]");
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
            "load <vehicleGuid> <slot> <wcid>  - load deployable into vehicle cargo bed\n" +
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
                CommandHandlerHelper.WriteOutputInfo(session, "usage: @deployable spawn <wcid> [x y z] | load <vGuid> <slot> <wcid> | preset base | fuel <guid> <amount> | monsters <guid> <on|off> | list | despawn <guid|all>");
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
                case "load":
                {
                    if (parameters.Length < 4)
                    {
                        CommandHandlerHelper.WriteOutputInfo(session, "usage: @deployable load <vehicleGuid> <slot> <wcid>");
                        return;
                    }

                    uint vGuid;
                    if (parameters[1].StartsWith("0x", StringComparison.OrdinalIgnoreCase))
                        uint.TryParse(parameters[1].Substring(2), System.Globalization.NumberStyles.HexNumber, null, out vGuid);
                    else
                        uint.TryParse(parameters[1], out vGuid);

                    if (!int.TryParse(parameters[2], out var slot) || (slot != 0 && slot != 1))
                    {
                        CommandHandlerHelper.WriteOutputInfo(session, "slot must be 0 or 1");
                        return;
                    }

                    if (!uint.TryParse(parameters[3], out var wcid))
                    {
                        CommandHandlerHelper.WriteOutputInfo(session, "invalid wcid");
                        return;
                    }

                    var v = VehicleManager.Get(vGuid);
                    if (v == null)
                    {
                        CommandHandlerHelper.WriteOutputInfo(session, $"vehicle 0x{vGuid:X8} not found");
                        return;
                    }

                    bool isFull = wcid is 4000010 or 4000011 or 4000012 or 4000014 or 4000002;
                    bool loaded;
                    if (isFull)
                        loaded = v.LoadFullPallet(wcid);
                    else
                        loaded = v.LoadHalfPallet(slot, wcid);

                    if (loaded)
                        CommandHandlerHelper.WriteOutputInfo(session, $"loaded wcid {wcid} onto vehicle 0x{vGuid:X8} (slot {slot}, mask 0x{v.CargoMask:X2})");
                    else
                        CommandHandlerHelper.WriteOutputInfo(session, $"failed to load wcid {wcid} onto vehicle 0x{vGuid:X8} (bed occupied or incompatible)");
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
                    CommandHandlerHelper.WriteOutputInfo(session, "usage: @deployable spawn <wcid> [x y z] | load <vGuid> <slot> <wcid> | preset base | fuel <guid> <amount> | monsters <guid> <on|off> | list | despawn <guid|all>");
                    return;
            }
        }
    }
}
