using System;
using System.Linq;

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
    }
}
