using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Numerics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using ACE.Database;
using ACE.Database.Models.Shard;
using ACE.Entity;
using ACE.Entity.Enum;
using ACE.Entity.Enum.Properties;
using ACE.Entity.Models;
using ACE.Server.Command.Handlers;
using ACE.Server.Entity.Actions;
using ACE.Server.Factories;
using ACE.Server.Managers;
using ACE.Server.Vehicles;
using ACE.Server.Vehicles.AirDefense;
using ACE.Server.Vehicles.Deployables;
using ACE.Server.WorldObjects;
using log4net;

namespace ACE.Server.Economy
{
    /// <summary>
    /// Phase E (F17) Loopback-Only Opt-In HTTP + WebSocket Agent Gateway (127.0.0.1:8090).
    /// Enforces constant-time Bearer token auth (fail-closed 401), dispatches mutating actions
    /// onto WorldManager.EnqueueAction, routes all commands through the exact same C# physical
    /// validation pipeline as human players, and broadcasts real-time siege/convoy WS alerts.
    /// </summary>
    public static class AgentGatewayService
    {
        private static readonly ILog log = LogManager.GetLogger(System.Reflection.MethodBase.GetCurrentMethod().DeclaringType);

        public const string BindHost = "127.0.0.1";
        public const int DefaultPort = 8090;

        private static readonly JsonSerializerOptions JsonOpts = new()
        {
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
            WriteIndented = false,
        };

        private static readonly object _lifecycleLock = new();
        private static readonly object _headlessDispatchLock = new();
        private static readonly ConcurrentDictionary<Guid, WebSocket> _wsClients = new();
        private static readonly SemaphoreSlim _wsSendLock = new(1, 1);

        private static HttpListener _listener;
        private static CancellationTokenSource _cts;
        private static Task _acceptTask;
        private static int _activePort = DefaultPort;
        private static volatile bool _isRunning;
        private static uint _fallbackCoinGuid = 0x75800000u;

        public static bool? EnabledOverride { get; set; }
        public static string TokenOverride { get; set; }
        public static Func<uint, Player> TestActorResolver { get; set; }

        public static int Port => _activePort;
        public static string Prefix => $"http://{BindHost}:{_activePort}/";
        public static bool IsRunning => _isRunning;
        public static int WebSocketClientCount => _wsClients.Count;

        public static bool Enabled
        {
            get
            {
                if (EnabledOverride.HasValue)
                    return EnabledOverride.Value;
                try
                {
                    return PropertyManager.GetBool("agent_gateway_enabled", false).Item;
                }
                catch
                {
                    return false;
                }
            }
        }

        public static string ConfiguredToken
        {
            get
            {
                if (TokenOverride != null)
                    return TokenOverride;
                try
                {
                    return PropertyManager.GetString("agent_gateway_token", "").Item ?? "";
                }
                catch
                {
                    return "";
                }
            }
        }

        public static void Initialize()
        {
            EnsureSubscribed();
            if (Enabled)
                Start(DefaultPort);
        }

        public static void OnConfigUpdated()
        {
            EnsureSubscribed();
            if (Enabled)
            {
                if (!_isRunning)
                    Start(_activePort > 0 ? _activePort : DefaultPort);
            }
            else
            {
                if (_isRunning)
                    Stop();
            }
        }

        public static void EnsureSubscribed()
        {
            lock (_lifecycleLock)
            {
                SiegeManager.SiegeAlertRaised -= OnSiegeAlertRaised;
                SiegeManager.SiegeAlertRaised += OnSiegeAlertRaised;

                LogisticsEngine.ConvoyInterdicted -= OnConvoyInterdicted;
                LogisticsEngine.ConvoyInterdicted += OnConvoyInterdicted;
            }
        }

        public static int Start(int port = DefaultPort)
        {
            EnsureSubscribed();

            lock (_lifecycleLock)
            {
                if (_isRunning && _listener != null && (port == 0 || port == _activePort))
                    return _activePort;

                StopLocked();

                int targetPort = port > 0 ? port : AllocateEphemeralLoopbackPort();
                HttpListener listener = null;
                Exception lastEx = null;

                for (int attempt = 0; attempt < 3; attempt++)
                {
                    try
                    {
                        var candidate = new HttpListener();
                        candidate.Prefixes.Add($"http://{BindHost}:{targetPort}/");
                        candidate.Start();
                        listener = candidate;
                        break;
                    }
                    catch (Exception ex) when (port == 0 && attempt < 2)
                    {
                        lastEx = ex;
                        targetPort = AllocateEphemeralLoopbackPort();
                    }
                }

                if (listener == null)
                    throw lastEx ?? new InvalidOperationException($"Failed to start AgentGatewayService on {BindHost}:{targetPort}.");

                _activePort = targetPort;
                _listener = listener;
                _cts = new CancellationTokenSource();
                _isRunning = true;
                var token = _cts.Token;
                _acceptTask = Task.Run(() => AcceptLoopAsync(listener, token), token);
                log.Info($"[AGENT_GATEWAY] Listening strictly on {Prefix} (loopback only).");
                return _activePort;
            }
        }

        public static void Stop()
        {
            lock (_lifecycleLock)
            {
                StopLocked();
            }
        }

        public static void ResetForTesting()
        {
            Stop();
            EnabledOverride = null;
            TokenOverride = null;
            TestActorResolver = null;
            _activePort = DefaultPort;
        }

        private static void StopLocked()
        {
            _isRunning = false;

            try { _cts?.Cancel(); } catch { }

            foreach (var kvp in _wsClients.ToArray())
            {
                if (_wsClients.TryRemove(kvp.Key, out var ws))
                {
                    try
                    {
                        if (ws.State == WebSocketState.Open || ws.State == WebSocketState.CloseReceived)
                            ws.CloseAsync(WebSocketCloseStatus.NormalClosure, "Gateway stopping", CancellationToken.None).Wait(250);
                        ws.Dispose();
                    }
                    catch { }
                }
            }

            if (_listener != null)
            {
                try { _listener.Stop(); } catch { }
                try { _listener.Close(); } catch { }
                _listener = null;
            }

            if (_acceptTask != null)
            {
                try { _acceptTask.Wait(500); } catch { }
                _acceptTask = null;
            }

            _cts?.Dispose();
            _cts = null;
        }

        private static int AllocateEphemeralLoopbackPort()
        {
            using var tcp = new TcpListener(IPAddress.Loopback, 0);
            tcp.Start();
            int port = ((IPEndPoint)tcp.LocalEndpoint).Port;
            tcp.Stop();
            return port;
        }

        public static bool ConstantTimeEquals(string provided, string expected)
        {
            if (string.IsNullOrWhiteSpace(provided) || string.IsNullOrWhiteSpace(expected))
                return false;

            Span<byte> a = stackalloc byte[32];
            Span<byte> b = stackalloc byte[32];
            SHA256.HashData(Encoding.UTF8.GetBytes(provided), a);
            SHA256.HashData(Encoding.UTF8.GetBytes(expected), b);
            return CryptographicOperations.FixedTimeEquals(a, b);
        }

        public static Task<T> DispatchOnWorldThreadAsync<T>(Func<T> work, CancellationToken ct = default)
        {
            if (!WorldManager.WorldActive)
            {
                lock (_headlessDispatchLock)
                    return Task.FromResult(work());
            }

            var tcs = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
            WorldManager.EnqueueAction(new ActionEventDelegate(() =>
            {
                if (ct.IsCancellationRequested)
                {
                    tcs.TrySetCanceled(ct);
                    return;
                }
                try
                {
                    tcs.TrySetResult(work());
                }
                catch (Exception ex)
                {
                    tcs.TrySetException(ex);
                }
            }));

            return tcs.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);
        }

        private static async Task AcceptLoopAsync(HttpListener listener, CancellationToken ct)
        {
            while (!ct.IsCancellationRequested && _isRunning)
            {
                HttpListenerContext ctx;
                try
                {
                    ctx = await listener.GetContextAsync().ConfigureAwait(false);
                }
                catch (HttpListenerException)
                {
                    break;
                }
                catch (ObjectDisposedException)
                {
                    break;
                }
                catch (OperationCanceledException)
                {
                    break;
                }
                catch (Exception ex)
                {
                    if (!ct.IsCancellationRequested)
                        log.Warn($"[AGENT_GATEWAY] Accept error: {ex.Message}");
                    continue;
                }

                _ = Task.Run(() => HandleContextSafeAsync(ctx, ct), ct);
            }
        }

        private static async Task HandleContextSafeAsync(HttpListenerContext ctx, CancellationToken ct)
        {
            try
            {
                var req = ctx.Request;
                var resp = ctx.Response;
                var path = (req.Url?.AbsolutePath ?? "/").TrimEnd('/');
                if (path.Length == 0) path = "/";

                bool isWsPath = string.Equals(path, "/ws", StringComparison.OrdinalIgnoreCase);
                string providedToken = ExtractBearerToken(req.Headers["Authorization"]);
                if (isWsPath && string.IsNullOrWhiteSpace(providedToken))
                    providedToken = req.QueryString["token"];

                string expectedToken = ConfiguredToken;
                if (!ConstantTimeEquals(providedToken, expectedToken))
                {
                    await WriteJsonAsync(resp, 401, new { error = "Unauthorized" }, ct).ConfigureAwait(false);
                    return;
                }

                if (isWsPath)
                {
                    if (!req.IsWebSocketRequest)
                    {
                        await WriteJsonAsync(resp, 400, new { error = "WebSocket upgrade required on /ws." }, ct).ConfigureAwait(false);
                        return;
                    }
                    await HandleWebSocketAsync(ctx, ct).ConfigureAwait(false);
                    return;
                }

                var method = req.HttpMethod?.ToUpperInvariant() ?? "GET";
                if (method == "GET")
                {
                    await HandleGetAsync(path, req, resp, ct).ConfigureAwait(false);
                    return;
                }

                if (method == "POST")
                {
                    string bodyStr;
                    using (var reader = new StreamReader(req.InputStream, req.ContentEncoding ?? Encoding.UTF8))
                        bodyStr = await reader.ReadToEndAsync(ct).ConfigureAwait(false);

                    JsonElement body = default;
                    if (!string.IsNullOrWhiteSpace(bodyStr))
                    {
                        try
                        {
                            using var doc = JsonDocument.Parse(bodyStr);
                            body = doc.RootElement.Clone();
                        }
                        catch (JsonException)
                        {
                            await WriteJsonAsync(resp, 400, new { error = "Malformed JSON body." }, ct).ConfigureAwait(false);
                            return;
                        }
                    }

                    await HandlePostAsync(path, body, resp, ct).ConfigureAwait(false);
                    return;
                }

                await WriteJsonAsync(resp, 405, new { error = $"Method {method} not allowed." }, ct).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                try
                {
                    await WriteJsonAsync(ctx.Response, 500, new { error = ex.Message }, ct).ConfigureAwait(false);
                }
                catch { }
            }
        }

        private static string ExtractBearerToken(string authHeader)
        {
            if (string.IsNullOrWhiteSpace(authHeader))
                return null;
            const string prefix = "Bearer ";
            if (!authHeader.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                return null;
            return authHeader[prefix.Length..].Trim();
        }

        private static async Task HandleGetAsync(string path, HttpListenerRequest req, HttpListenerResponse resp, CancellationToken ct)
        {
            if (string.Equals(path, "/api/v1/world/towns", StringComparison.OrdinalIgnoreCase))
            {
                TownEconomyManager.EnsureInitialized();
                var list = new List<object>(TownRegistry.AllTowns.Count);
                foreach (var def in TownRegistry.AllTowns.OrderBy(t => t.TownId))
                {
                    var state = TownEconomyManager.GetTownState(def.TownId);
                    var siege = SiegeManager.GetSiegeState(def.TownId);
                    list.Add(new
                    {
                        townId = def.TownId,
                        name = def.Name,
                        continent = def.Continent,
                        tier = def.Tier.ToString(),
                        anchorLandblock = def.AnchorLandblock,
                        worldX = def.WorldX,
                        worldY = def.WorldY,
                        worldZ = def.WorldZ,
                        state = siege?.State ?? state?.Control.State ?? "UNCLAIMED_COLD",
                        ownerMonarchId = siege?.OwnerMonarchId ?? state?.Control.OwnerMonarchId ?? 0u,
                        attackerMonarchId = siege?.AttackerMonarchId ?? state?.Control.AttackerMonarchId ?? 0u,
                        holdElapsedSec = siege?.HoldElapsedSec ?? 0.0,
                        supplyMeterSec = siege?.SupplyMeterSec ?? 0.0,
                        starvingSec = siege?.StarvingSec ?? 0.0,
                        treasuryPyreals = siege?.TreasuryPyreals ?? state?.Control.TreasuryPyreals ?? 0L,
                        escrowPyreals = siege?.EscrowPyreals ?? state?.Control.EscrowPyreals ?? 0L,
                        clearinghouseReservePyreals = siege?.ClearinghouseReservePyreals ?? state?.Control.ClearinghouseReservePyreals ?? 0L,
                        tariffBuyMul = state?.Control.TariffBuyMul ?? 1.0f,
                        tariffSellMul = state?.Control.TariffSellMul ?? 1.0f,
                        hasStarterHearth = TownEconomyManager.HasPublicStarterHearth(def.AnchorLandblock),
                    });
                }
                await WriteJsonAsync(resp, 200, new { count = list.Count, towns = list }, ct).ConfigureAwait(false);
                return;
            }

            if (TryMatchTownSubRoute(path, "ledger", out uint ledgerTownId))
            {
                var def = TownRegistry.GetById(ledgerTownId);
                var state = TownEconomyManager.GetTownState(ledgerTownId);
                if (def == null || state == null)
                {
                    await WriteJsonAsync(resp, 404, new { error = $"Town {ledgerTownId} not found." }, ct).ConfigureAwait(false);
                    return;
                }

                object payload;
                lock (state.SyncRoot)
                {
                    var ledgers = state.Ledgers.Values
                        .Select(l => new
                        {
                            townId = l.TownId,
                            vendorGuid = l.VendorGuid,
                            itemWcid = l.ItemWcid,
                            stockQty = l.StockQty,
                            tillPyreals = l.TillPyreals,
                            tillCapPyreals = l.TillCapPyreals,
                            unitPriceOverride = l.UnitPriceOverride,
                        })
                        .ToList();
                    var warehouse = state.Warehouses.Values
                        .Select(w => new
                        {
                            townId = w.TownId,
                            commodityId = w.CommodityId,
                            gradeBps = w.GradeBps,
                            qty = w.Qty,
                            freshnessPct = w.FreshnessPct,
                            poweredReefer = w.PoweredReefer,
                        })
                        .ToList();
                    long spendable = state.Control.State is "CONTESTED_HOLD" or "STARVING"
                        ? 0L
                        : Math.Max(0L, state.Control.TreasuryPyreals - state.Control.ClearinghouseReservePyreals);

                    payload = new
                    {
                        townId = def.TownId,
                        name = def.Name,
                        state = state.Control.State,
                        ownerMonarchId = state.Control.OwnerMonarchId,
                        treasuryPyreals = state.Control.TreasuryPyreals,
                        escrowPyreals = state.Control.EscrowPyreals,
                        clearinghouseReservePyreals = state.Control.ClearinghouseReservePyreals,
                        spendablePyreals = spendable,
                        tillCapPyreals = state.TownTillCapPyreals,
                        tariffBuyMul = state.Control.TariffBuyMul,
                        tariffSellMul = state.Control.TariffSellMul,
                        vendorLedgers = ledgers,
                        warehouseStock = warehouse,
                    };
                }
                await WriteJsonAsync(resp, 200, payload, ct).ConfigureAwait(false);
                return;
            }

            if (TryMatchTownSubRoute(path, "siege", out uint siegeTownId))
            {
                var snap = SiegeManager.GetSiegeState(siegeTownId);
                if (snap == null)
                {
                    await WriteJsonAsync(resp, 404, new { error = $"Town {siegeTownId} not found." }, ct).ConfigureAwait(false);
                    return;
                }
                await WriteJsonAsync(resp, 200, snap, ct).ConfigureAwait(false);
                return;
            }

            if (string.Equals(path, "/api/v1/geology/surveys", StringComparison.OrdinalIgnoreCase))
            {
                var basins = GeologyService.AllBasins.Select(b => new
                {
                    basinId = b.BasinId,
                    name = b.Name,
                    continentId = b.ContinentId,
                    centerLandblock = b.AnchorLandblock,
                    worldX = b.WorldX,
                    worldY = b.WorldY,
                    terrainCodes = b.TerrainCodes,
                    isWetMarsh = b.IsWetMarsh,
                }).ToList();

                var deposits = GeologyService.GetAllDeposits().Select(d => new
                {
                    depositId = d.DepositId,
                    basinId = d.BasinId,
                    landblockId = d.LandblockId,
                    depthM = d.DepthM,
                    resourceType = d.ResourceType,
                    gradeBps = d.GradeBps,
                    apiGravity = d.ApiGravity,
                    sulfurBps = d.SulfurBps,
                    remainingTonnes = d.RemainingTonnes,
                    coredFlag = d.CoredFlag,
                }).ToList();

                var facilities = IndustryManager.GetAllPersistedFacilities().Select(f => new
                {
                    facilityGuid = f.FacilityGuid,
                    wcid = f.Wcid,
                    ownerMonarchId = f.OwnerMonarchId,
                    townId = f.TownId,
                    depositId = f.DepositId,
                    activeRecipeId = f.ActiveRecipeId,
                    powerKw = f.PowerKw,
                }).ToList();

                await WriteJsonAsync(resp, 200, new { basins, deposits, facilities }, ct).ConfigureAwait(false);
                return;
            }

            if (string.Equals(path, "/api/v1/logistics/routes", StringComparison.OrdinalIgnoreCase))
            {
                LogisticsNavGraph nav;
                try
                {
                    nav = LogisticsNavGraph.LoadDefault();
                }
                catch (Exception ex)
                {
                    await WriteJsonAsync(resp, 500, new { error = $"Navigation graph unavailable: {ex.Message}" }, ct).ConfigureAwait(false);
                    return;
                }

                if (nav.HasInnerSeaLane())
                {
                    await WriteJsonAsync(resp, 500, new { error = "Forbidden Item 2 lane detected in nav graph." }, ct).ConfigureAwait(false);
                    return;
                }

                var ports = nav.Ports.Select(p => new
                {
                    portId = p.PortId,
                    id = p.Id,
                    name = p.Name,
                    basin = LogisticsNavGraph.OuterOceanBasin,
                    continent = p.Continent,
                    landblockId = p.LandblockId,
                    x = p.X,
                    y = p.Y,
                    z = p.Z,
                }).ToList();

                var seaLanes = nav.SeaLanes.Select(l => new
                {
                    id = l.Id,
                    from = l.From,
                    to = l.To,
                    fromName = l.FromName,
                    toName = l.ToName,
                    basin = LogisticsNavGraph.OuterOceanBasin,
                    mode = l.Mode,
                    lengthM = l.LengthM,
                }).ToList();

                var routes = nav.Routes.Select(r => new
                {
                    fromId = r.FromId,
                    toId = r.ToId,
                    fromName = r.FromName,
                    toName = r.ToName,
                    mode = r.Mode,
                    basin = LogisticsNavGraph.OuterOceanBasin,
                    totalLengthM = r.TotalLengthM,
                }).ToList();

                await WriteJsonAsync(resp, 200, new
                {
                    basin = LogisticsNavGraph.OuterOceanBasin,
                    townCount = nav.Towns.Count,
                    portCount = ports.Count,
                    ports,
                    seaLanes,
                    routes,
                }, ct).ConfigureAwait(false);
                return;
            }

            if (string.Equals(path, "/api/v1/logistics/convoys", StringComparison.OrdinalIgnoreCase))
            {
                var convoys = LogisticsEngine.GetAllConvoys().Select(c =>
                {
                    lock (c.SyncRoot)
                    {
                        return new
                        {
                            convoyId = c.ConvoyId,
                            ownerMonarchId = c.OwnerMonarchId,
                            vehicleGuid = c.VehicleGuid,
                            vehicleKind = c.VehicleKind,
                            vehicleClass = c.VehicleClass,
                            lodState = c.LodState.ToString(),
                            status = c.Status.ToString(),
                            originTownId = c.OriginTownId,
                            destTownId = c.DestTownId,
                            originPortId = c.OriginPortId,
                            destPortId = c.DestPortId,
                            originLandblockId = c.OriginLandblockId,
                            containerKind = c.ContainerKind,
                            commodityId = c.CommodityId,
                            commodityQty = c.CommodityQty,
                            splineSM = c.SplineSM,
                            fuelLiters = c.FuelLiters,
                            worldX = c.WorldX,
                            worldY = c.WorldY,
                            worldZ = c.WorldZ,
                            headingRad = c.HeadingRad,
                            radarDetected = c.RadarDetected,
                        };
                    }
                }).ToList();

                await WriteJsonAsync(resp, 200, new { count = convoys.Count, convoys }, ct).ConfigureAwait(false);
                return;
            }

            if (string.Equals(path, "/api/v1/monarch/orders", StringComparison.OrdinalIgnoreCase))
            {
                uint? filterTownId = null;
                var townParam = req.QueryString["townId"];
                if (!string.IsNullOrWhiteSpace(townParam) && uint.TryParse(townParam, out var parsedTid) && parsedTid != 0)
                    filterTownId = parsedTid;

                var orders = TownEconomyManager.GetOrders(filterTownId).Select(o => new
                {
                    orderId = o.OrderId,
                    monarchId = o.MonarchId,
                    townId = o.TownId,
                    orderType = o.OrderType,
                    itemWcid = o.ItemWcid,
                    commodityId = o.CommodityId,
                    targetQty = o.TargetQty,
                    remainingQty = o.RemainingQty,
                    rewardPyreals = o.RewardPyreals,
                    claimedByGuid = o.ClaimedByGuid,
                    status = o.Status,
                    createdUtc = o.CreatedUtc,
                    updatedUtc = o.UpdatedUtc,
                }).ToList();

                await WriteJsonAsync(resp, 200, new { count = orders.Count, orders }, ct).ConfigureAwait(false);
                return;
            }

            await WriteJsonAsync(resp, 404, new { error = $"Unknown endpoint {path}" }, ct).ConfigureAwait(false);
        }

        private static async Task HandlePostAsync(string path, JsonElement body, HttpListenerResponse resp, CancellationToken ct)
        {
            if (TryMatchTownSubRoute(path, "siege", out uint siegeTownId))
            {
                var (status, payload) = await DispatchOnWorldThreadAsync(() => ExecuteTownSiegePost(siegeTownId, body), ct).ConfigureAwait(false);
                await WriteJsonAsync(resp, status, payload, ct).ConfigureAwait(false);
                return;
            }

            if (string.Equals(path, "/api/v1/geology/surveys", StringComparison.OrdinalIgnoreCase))
            {
                var (status, payload) = await DispatchOnWorldThreadAsync(() => ExecuteGeologySurveyPost(body), ct).ConfigureAwait(false);
                await WriteJsonAsync(resp, status, payload, ct).ConfigureAwait(false);
                return;
            }

            if (string.Equals(path, "/api/v1/industry/facilities", StringComparison.OrdinalIgnoreCase))
            {
                var (status, payload) = await DispatchOnWorldThreadAsync(() => ExecuteIndustryFacilityPost(body), ct).ConfigureAwait(false);
                await WriteJsonAsync(resp, status, payload, ct).ConfigureAwait(false);
                return;
            }

            if (string.Equals(path, "/api/v1/logistics/convoys", StringComparison.OrdinalIgnoreCase))
            {
                var (status, payload) = await DispatchOnWorldThreadAsync(() => ExecuteLogisticsConvoyPost(body), ct).ConfigureAwait(false);
                await WriteJsonAsync(resp, status, payload, ct).ConfigureAwait(false);
                return;
            }

            if (string.Equals(path, "/api/v1/monarch/orders", StringComparison.OrdinalIgnoreCase))
            {
                var (status, payload) = await DispatchOnWorldThreadAsync(() => ExecuteMonarchOrderPost(body), ct).ConfigureAwait(false);
                await WriteJsonAsync(resp, status, payload, ct).ConfigureAwait(false);
                return;
            }

            await WriteJsonAsync(resp, 404, new { error = $"Unknown endpoint {path}" }, ct).ConfigureAwait(false);
        }

        private static (int Status, object Payload) ExecuteTownSiegePost(uint townId, JsonElement body)
        {
            var snap = SiegeManager.GetSiegeState(townId);
            if (snap == null)
                return (404, new { error = $"Town {townId} not found." });

            string action = GetJsonString(body, "action").ToLowerInvariant();
            if (action == "probe_alert")
            {
                string alertType = GetJsonString(body, "alertType", "supply_low");
                if (alertType is not ("siege_started" or "supply_low" or "convoy_interdicted" or "town_flipped"))
                    return (400, new { error = $"Unsupported alertType '{alertType}'." });

                string message = GetJsonString(body, "message", $"Gateway alert probe: {alertType} on town {townId}");
                if (alertType == "convoy_interdicted")
                {
                    BroadcastAlertPayload("convoy_interdicted", townId, 0UL, 0u, 0u, message);
                }
                else
                {
                    EnsureSubscribed();
                    SiegeManager.RaiseSiegeAlert(townId, alertType, message);
                }
                return (200, new { ok = true, alertType, townId, message });
            }

            var actor = ResolveActor(body);
            if (actor == null)
                return (403, new { error = "Physical online player actor required for siege actions." });

            switch (action)
            {
                case "claim":
                {
                    if (!TownCommands.IsAllegianceMonarch(actor))
                        return (403, new { error = "Only an Allegiance Monarch may submit a Town Charter claim." });
                    if (actor.Location == null || actor.Location.Indoors)
                        return (422, new { error = $"Actor must be outdoors within {SiegeManager.ControlRingRadiusM:0}m of the Town Control Node." });

                    var def = TownRegistry.GetById(townId);
                    bool withinRing;
                    if (SiegeManager.TryGetHydratedControlNode(townId, out var node))
                    {
                        withinRing = node.IsPlayerInsideControlRing(actor);
                    }
                    else
                    {
                        var (px, py, _) = Vehicle.ToGlobal(actor.Location);
                        withinRing = SiegeManager.IsWithinControlRing((float)Math.Sqrt(Math.Pow(px - def.WorldX, 2) + Math.Pow(py - def.WorldY, 2)));
                    }
                    if (!withinRing)
                        return (422, new { error = $"Actor must stand within {SiegeManager.ControlRingRadiusM:0}m of {def.Name}'s Town Control Node." });

                    var charter = TownCommands.FindTownCharterItem(actor);
                    if (!SiegeManager.TryStartClaim(townId, actor, charter != null, out var err))
                        return (422, new { error = err });

                    TownCommands.ConsumeCharterItem(actor, charter);
                    return (200, new { ok = true, message = err, siege = SiegeManager.GetSiegeState(townId) });
                }

                case "deliver_supply":
                {
                    uint originLb = GetJsonUInt(body, "originLandblockId");
                    if (!TryParseOptionalPositiveFiniteDouble(body, "supplyPoints", 10.0, out double supplyPoints))
                        return (422, new { error = "Positive finite supplyPoints required for supply delivery." });
                    double? explicitDistanceM = TryGetJsonDouble(body, "distanceM");
                    double fuelLiters = GetJsonDouble(body, "fuelLiters", 0.0);

                    if (!double.IsFinite(fuelLiters) || fuelLiters <= 0.0)
                        return (422, new { error = "Positive finite fuelLiters required for supply delivery." });
                    if (explicitDistanceM.HasValue && (!double.IsFinite(explicitDistanceM.Value) || explicitDistanceM.Value < SiegeManager.MinProvenanceDistanceM))
                        return (422, new { error = $"Origin-provenance check failed: distance {explicitDistanceM.Value:0.0}m < {SiegeManager.MinProvenanceDistanceM:0}m." });

                    var hydrated = SiegeManager.GetHydratedEntities(townId);
                    if (hydrated != null && hydrated.BeaconGuid != 0 &&
                        DeployableManager.GetDeployable(hydrated.BeaconGuid) is ForwardSiegeBeaconDeployable beacon &&
                        !beacon.IsDestroyed && beacon.Location != null && actor.Location != null)
                    {
                        var (px, py, pz) = Vehicle.ToGlobal(actor.Location);
                        var dist = Vector3.Distance(beacon.GlobalPosition, new Vector3((float)px, (float)py, (float)pz));
                        if (dist > ForwardSiegeBeaconDeployable.DeliveryRadiusM)
                            return (422, new { error = $"Actor must be within {ForwardSiegeBeaconDeployable.DeliveryRadiusM:0}m of Forward Siege Beacon." });
                    }

                    if (!SiegeManager.DeliverSiegeSupply(townId, originLb, supplyPoints, actor, out var err))
                        return (422, new { error = err });

                    return (200, new { ok = true, message = err, siege = SiegeManager.GetSiegeState(townId) });
                }

                default:
                    return (400, new { error = $"Unsupported siege action '{action}'." });
            }
        }

        private static (int Status, object Payload) ExecuteGeologySurveyPost(JsonElement body)
        {
            var actor = ResolveActor(body);
            if (actor == null)
                return (403, new { error = "Physical online player actor required for geophysical prospecting." });

            var reqMsg = new IndustryProspecting
            {
                ToolGuid = GetJsonUInt(body, "toolGuid"),
                ToolKind = GetJsonUInt(body, "toolKind"),
                Mode = (byte)Math.Clamp(GetJsonUInt(body, "mode"), 0u, 255u),
                Cell = GetJsonUInt(body, "cell"),
                Position = new Vector3(
                    (float)GetJsonDouble(body, "x", 0.0),
                    (float)GetJsonDouble(body, "y", 0.0),
                    (float)GetJsonDouble(body, "z", 0.0)),
            };

            var result = GeologyService.HandleProspectingRequest(actor, reqMsg, out var error);
            if (result == null)
                return (422, new { error = error ?? "Prospecting request rejected." });

            return (200, new
            {
                ok = true,
                depositId = result.DepositId,
                landblockId = result.LandblockId,
                toolKind = result.ToolKind,
                flags = result.Flags,
                terrainCode = result.TerrainCode,
                resourceKind = result.ResourceKind,
                depthM = result.DepthM,
                gradeBps = result.GradeBps,
                apiGravity = result.ApiGravity,
                sulfurBps = result.SulfurBps,
                remainingTonnes = result.RemainingTonnes,
            });
        }

        private static (int Status, object Payload) ExecuteIndustryFacilityPost(JsonElement body)
        {
            var actor = ResolveActor(body);
            if (actor == null)
                return (403, new { error = "Physical online player actor required for facility operations." });

            var actionMsg = new IndustryFacilityAction
            {
                FacilityGuid = GetJsonUInt(body, "facilityGuid"),
                Action = (byte)Math.Clamp(GetJsonUInt(body, "action"), 0u, 255u),
                RecipeId = GetJsonUInt(body, "recipeId"),
                Param = GetJsonUInt(body, "param"),
            };

            var state = IndustryManager.HandleFacilityAction(actor, actionMsg, out var error);
            if (state == null)
                return (422, new { error = error ?? "Facility action rejected." });

            return (200, new
            {
                ok = true,
                facilityGuid = state.FacilityGuid,
                kind = state.Kind,
                townId = state.TownId,
                depositId = state.DepositId,
                ownerMonarchId = state.OwnerMonarchId,
                status = state.Status,
                onlineFlags = state.OnlineFlags,
                powerWatts = state.PowerWatts,
                bufferJoules = state.BufferJoules,
                progressPct = state.ProgressPct,
                recipeId = state.RecipeId,
            });
        }

        private static (int Status, object Payload) ExecuteLogisticsConvoyPost(JsonElement body)
        {
            string action = GetJsonString(body, "action", "dispatch").ToLowerInvariant();
            if (action is "deliver_siege_supply" or "deliver_supply")
            {
                uint townId = GetJsonUInt(body, "townId");
                if (TownEconomyManager.GetTownState(townId) == null)
                    return (404, new { error = $"Town {townId} not found." });

                uint originLb = GetJsonUInt(body, "originLandblockId");
                double? distanceM = TryGetJsonDouble(body, "distanceM");
                double fuelLiters = GetJsonDouble(body, "fuelLiters", 0.0);
                if (!TryParseOptionalPositiveFiniteDouble(body, "supplyPoints", 10.0, out double supplyPoints))
                    return (422, new { error = "Convoy delivery rejected: supplyPoints must be a positive finite number." });

                if (!double.IsFinite(fuelLiters) || fuelLiters <= 0.0)
                    return (422, new { error = "Convoy delivery rejected: fuelLiters must be > 0." });

                if (distanceM.HasValue && (!double.IsFinite(distanceM.Value) || distanceM.Value < SiegeManager.MinProvenanceDistanceM))
                    return (422, new { error = $"Origin-provenance check failed: distance {distanceM.Value:0.0}m < {SiegeManager.MinProvenanceDistanceM:0}m required." });

                if (!SiegeManager.HasValidSupplyProvenance(originLb, townId))
                    return (422, new { error = $"Origin-provenance check failed for landblock 0x{originLb:X8}." });

                var actor = ResolveActor(body);
                if (actor == null)
                    return (403, new { error = "Physical online player actor required for siege supply delivery." });

                var hydrated = SiegeManager.GetHydratedEntities(townId);
                if (hydrated != null && hydrated.BeaconGuid != 0 &&
                    DeployableManager.GetDeployable(hydrated.BeaconGuid) is ForwardSiegeBeaconDeployable beacon &&
                    !beacon.IsDestroyed && beacon.Location != null && actor.Location != null)
                {
                    var (px, py, pz) = Vehicle.ToGlobal(actor.Location);
                    var dist = Vector3.Distance(beacon.GlobalPosition, new Vector3((float)px, (float)py, (float)pz));
                    if (dist > ForwardSiegeBeaconDeployable.DeliveryRadiusM)
                        return (422, new { error = $"Move within {ForwardSiegeBeaconDeployable.DeliveryRadiusM:0}m of Forward Siege Beacon." });
                }

                if (!SiegeManager.DeliverSiegeSupply(townId, originLb, supplyPoints, actor, out var err))
                    return (422, new { error = err });

                return (200, new { ok = true, message = err, siege = SiegeManager.GetSiegeState(townId) });
            }

            var player = ResolveActor(body);
            if (player == null)
                return (403, new { error = "Physical online player actor required for convoy orders." });

            if (action == "interdict")
            {
                ulong convoyId = GetJsonULong(body, "convoyId");
                bool capture = GetJsonBool(body, "captureCargo", false);
                if (!LogisticsEngine.TryInterdictConvoy(convoyId, player, capture, out var err))
                    return (422, new { error = err });
                var interdicted = LogisticsEngine.GetConvoy(convoyId);
                return (200, new { ok = true, convoyId, status = interdicted?.Status.ToString() ?? "Interdicted" });
            }

            byte wireAction = action switch
            {
                "dispatch" => (byte)LogisticsConvoyAction.Dispatch,
                "abort" => (byte)LogisticsConvoyAction.Abort,
                "query" => (byte)LogisticsConvoyAction.Query,
                _ => 0,
            };
            if (wireAction == 0)
                return (400, new { error = $"Unsupported convoy action '{action}'." });

            var order = new LogisticsConvoyOrder
            {
                ConvoyId = GetJsonULong(body, "convoyId"),
                Action = wireAction,
                VehicleClass = (byte)Math.Clamp(GetJsonUInt(body, "vehicleClass", (uint)VehicleClass.HeavyTractor), 0u, 255u),
                Flags = (ushort)Math.Clamp(GetJsonUInt(body, "flags"), 0u, 65535u),
                OriginTownId = GetJsonUInt(body, "originTownId"),
                DestTownId = GetJsonUInt(body, "destTownId"),
                ContainerKind = GetJsonUInt(body, "containerKind"),
                CommodityId = GetJsonUInt(body, "commodityId"),
            };

            var msg = LogisticsEngine.HandleConvoyOrder(player, order, out var orderErr);
            if (msg == null)
                return (422, new { error = orderErr ?? "Convoy order rejected." });

            return (200, new
            {
                ok = true,
                convoyId = msg.ConvoyId,
                ownerMonarchId = msg.OwnerMonarchId,
                originTownId = msg.OriginTownId,
                destTownId = msg.DestTownId,
                status = ((LogisticsConvoyStatus)msg.Status).ToString(),
                lodState = ((LogisticsLodState)msg.LodState).ToString(),
                fuelLiters = msg.FuelLiters,
                splineSM = msg.SplineSM,
            });
        }

        private static (int Status, object Payload) ExecuteMonarchOrderPost(JsonElement body)
        {
            string action = GetJsonString(body, "action").ToLowerInvariant();
            uint townId = GetJsonUInt(body, "townId");

            bool? isMonarchFlag = TryGetJsonBool(body, "isMonarch");
            if (isMonarchFlag == false && action != "fulfill_order")
                return (403, new { error = "Rejected: Only the owning Allegiance Monarch may execute town policy orders." });

            var actor = ResolveActor(body);
            if (actor == null)
                return (403, new { error = "Rejected: Physical online player actor required." });

            if (action == "fulfill_order")
            {
                if (townId == 0 || TownEconomyManager.GetTownState(townId) == null)
                    return (404, new { error = $"Town {townId} not found." });

                if (!TownCommands.CanExecuteTownLogistics(actor, townId))
                    return (403, new { error = "Only sworn Allegiance members of the controlling Monarch may fulfill orders in this town." });

                uint itemWcid = GetJsonUInt(body, "itemWcid");
                uint npcGuid = GetJsonUInt(body, "npcGuid");
                WorldObject npc = npcGuid != 0 ? actor.CurrentLandblock?.GetObject(new ObjectGuid(npcGuid)) : null;
                if (npc == null)
                    return (422, new { error = "Online Trophy Collector NPC within the town is required to fulfill a procurement bounty." });

                if (!TownEconomyManager.IsProcurementDeskNpc(npc))
                    return (422, new { error = $"{npc.Name} is not a Town Procurement Desk / Trophy Collector NPC." });

                if (TownEconomyManager.ResolveTownId(npc) != townId)
                    return (422, new { error = $"{npc.Name} does not belong to town {townId}." });

                if (actor.Location == null || npc.Location == null)
                    return (422, new { error = "Actor and Trophy Collector NPC must both have valid world locations within 15 m." });

                var (ax, ay, az) = Vehicle.ToGlobal(actor.Location);
                var (nx, ny, nz) = Vehicle.ToGlobal(npc.Location);
                float npcDistanceM = Vector3.Distance(
                    new Vector3((float)ax, (float)ay, (float)az),
                    new Vector3((float)nx, (float)ny, (float)nz));
                if (npcDistanceM > 15.0f)
                    return (422, new { error = $"Move within 15 m of {npc.Name} to fulfill a procurement bounty ({npcDistanceM:0.0} m away)." });

                if (itemWcid == 0)
                    return (422, new { error = "Positive itemWcid is required." });

                var item = actor.GetInventoryItemsOfWCID(itemWcid).FirstOrDefault();
                if (item == null)
                    return (422, new { error = $"Actor inventory does not contain WCID {itemWcid}." });

                if (!TownEconomyManager.CanHandleTrophyTurnIn(npc, item, out var precheckErr, out var expectedPayout))
                    return (422, new { error = precheckErr });

                if (expectedPayout > 0)
                {
                    int neededSlots = (int)((expectedPayout + 24_999L) / 25_000L);
                    int freedSlots = (item.StackSize ?? 1) <= 1 ? 1 : 0;
                    if (actor.Inventory == null || actor.GetFreeInventorySlots() + freedSlots < neededSlots)
                        return (422, new { error = $"Inventory full: need {neededSlots} free slot(s) to receive {expectedPayout:N0}p payout." });
                }

                if (!TryConsumeOneTrophyUnit(actor, item, out var removedWholeItem, out int originalStackSize, out var consumeErr))
                    return (422, new { error = consumeErr });

                var turnInItem = removedWholeItem ?? item;
                if (!TownEconomyManager.TryHandleTrophyTurnInForPlayer(npc, turnInItem, actor.Guid.Full, out var payout, out var feedback, 1))
                {
                    RefundOneTrophyUnit(actor, item, removedWholeItem, originalStackSize);
                    return (422, new { error = feedback });
                }

                if (payout > 0 && !TryGrantPyrealsToPlayer(actor, payout, out var payoutErr))
                {
                    TownEconomyManager.RefundTrophyTurnIn(npc, turnInItem.WeenieClassId, payout, 1);
                    RefundOneTrophyUnit(actor, item, removedWholeItem, originalStackSize);
                    return (422, new { error = payoutErr });
                }

                if (removedWholeItem != null)
                {
                    if (actor.Session?.Network != null)
                        removedWholeItem.Destroy();
                    else
                    {
                        try { removedWholeItem.Destroy(false); } catch (NullReferenceException) { }
                    }
                }

                return (200, new { ok = true, payoutPyreals = payout, message = feedback });
            }

            if (action == "transfer_treasury")
            {
                uint fromTownId = GetJsonUInt(body, "fromTownId", townId);
                uint toTownId = GetJsonUInt(body, "toTownId");
                long amount = GetJsonLong(body, "amount");
                if (!TownCommands.CanModifyTownPolicy(actor, fromTownId) || !TownCommands.CanModifyTownPolicy(actor, toTownId))
                    return (403, new { error = "Rejected: Only the Allegiance Monarch owning both towns may transfer treasury funds." });
                uint monarchId = TownCommands.ResolveEffectiveMonarchId(actor);
                if (!TownEconomyManager.TryTransferTreasury(fromTownId, toTownId, monarchId, amount, out var err))
                    return (422, new { error = err });
                return (200, new { ok = true, fromTownId, toTownId, amount });
            }

            if (action == "set_price")
            {
                if (townId == 0 || TownEconomyManager.GetTownState(townId) == null)
                    return (404, new { error = $"Town {townId} not found." });
                if (!TownCommands.CanModifyTownPolicy(actor, townId))
                    return (403, new { error = "Rejected: Only the owning Allegiance Monarch may set vendor prices." });
                uint vendorGuid = GetJsonUInt(body, "vendorGuid");
                uint itemWcid = GetJsonUInt(body, "itemWcid");
                if (vendorGuid == 0 || itemWcid == 0)
                    return (400, new { error = "vendorGuid and itemWcid are required." });

                int? priceOverride;
                bool clearRequested = GetJsonBool(body, "clear", false);
                JsonElement unitPriceEl = default;
                bool hasUnitPriceProp = body.ValueKind == JsonValueKind.Object && body.TryGetProperty("unitPrice", out unitPriceEl);
                if (clearRequested || (hasUnitPriceProp && unitPriceEl.ValueKind == JsonValueKind.Null))
                {
                    priceOverride = null;
                }
                else if (hasUnitPriceProp && unitPriceEl.ValueKind == JsonValueKind.Number && unitPriceEl.TryGetInt64(out long up))
                {
                    if (up <= 0)
                        return (422, new { error = "unitPrice must be a positive integer (pass unitPrice: null or clear: true to clear override)." });
                    priceOverride = (int)Math.Min(int.MaxValue, up);
                }
                else
                {
                    return (422, new { error = "set_price requires a positive integer unitPrice, unitPrice: null, or clear: true." });
                }

                TownEconomyManager.SetVendorPriceOverride(townId, vendorGuid, itemWcid, priceOverride);
                return (200, new { ok = true, townId, vendorGuid, itemWcid, unitPriceOverride = priceOverride });
            }

            if (action == "set_tariff")
            {
                if (townId == 0 || TownEconomyManager.GetTownState(townId) == null)
                    return (404, new { error = $"Town {townId} not found." });
                if (!TownCommands.CanModifyTownPolicy(actor, townId))
                    return (403, new { error = "Rejected: Only the owning Allegiance Monarch may modify tariffs." });

                var (curBuy, curSell) = TownEconomyManager.GetTariffs(townId);
                float buyMul = (float)GetJsonDouble(body, "buyMul", curBuy);
                float sellMul = (float)GetJsonDouble(body, "sellMul", curSell);
                TownEconomyManager.SetTownTariffs(townId, buyMul, sellMul);
                var (actualBuy, actualSell) = TownEconomyManager.GetTariffs(townId);
                return (200, new { ok = true, townId, tariffBuyMul = actualBuy, tariffSellMul = actualSell });
            }

            byte orderAction = action switch
            {
                "create_bounty" => 1,
                "cancel_bounty" => 2,
                "set_till_cap" => 4,
                "set_diplomacy" => 5,
                _ => 0,
            };
            if (orderAction == 0)
                return (400, new { error = $"Unsupported monarch order action '{action}'." });

            if (orderAction is 1 or 2 or 4 && townId != 0 && TownEconomyManager.GetTownState(townId) == null)
                return (404, new { error = $"Town {townId} not found." });

            if ((orderAction is 1 or 2 or 4 && !TownCommands.CanModifyTownPolicy(actor, townId)) ||
                (orderAction == 5 && !TownCommands.IsAllegianceMonarch(actor)))
            {
                return (403, new { error = "Rejected: Only the owning Allegiance Monarch may modify town orders." });
            }

            ulong rewardOrCapPyreals = GetJsonULong(body, "rewardPyreals");
            if (orderAction == 4)
            {
                if (body.ValueKind != JsonValueKind.Object ||
                    !body.TryGetProperty("tillCapPyreals", out var capEl) ||
                    capEl.ValueKind != JsonValueKind.Number ||
                    !capEl.TryGetInt64(out long tillCap) ||
                    tillCap < 0)
                {
                    return (422, new { error = "set_till_cap requires a non-negative integer tillCapPyreals." });
                }
                rewardOrCapPyreals = (ulong)tillCap;
            }

            ulong requestedOrderId = GetJsonULong(body, "orderId");
            if (requestedOrderId > TownEconomyManager.MaxSafeJsUInt53)
                return (422, new { error = $"orderId exceeds safe 53-bit integer bound ({TownEconomyManager.MaxSafeJsUInt53})." });

            var msg = new EconomyMonarchOrder
            {
                OrderId = requestedOrderId,
                TownId = townId,
                Action = orderAction,
                TargetGuid = GetJsonUInt(body, "targetMonarchId"),
                ItemWcid = GetJsonUInt(body, "itemWcid"),
                Quantity = GetJsonUInt(body, "quantity", GetJsonUInt(body, "standing")),
                RewardPyreals = rewardOrCapPyreals,
                ParamF32 = (float)GetJsonDouble(body, "value", 1.0),
            };

            var reply = TownEconomyManager.HandleMonarchOrderAction(actor, msg, out var orderErr);
            if (reply == null)
                return (422, new { error = orderErr ?? "Monarch order rejected." });

            return (200, new
            {
                ok = true,
                orderId = reply.OrderId,
                monarchId = reply.MonarchId,
                townId = reply.TownId,
                orderType = reply.OrderType,
                status = reply.Status,
                itemWcid = reply.ItemWcid,
                quantity = reply.Quantity,
                rewardPyreals = reply.RewardPyreals,
            });
        }

        private static Player ResolveActor(JsonElement body)
        {
            uint actorGuid = GetJsonUInt(body, "actorGuid", GetJsonUInt(body, "playerGuid", GetJsonUInt(body, "monarchId", GetJsonUInt(body, "actorMonarchId"))));
            if (actorGuid == 0)
                return null;

            if (TestActorResolver != null)
            {
                var testActor = TestActorResolver(actorGuid);
                if (testActor != null)
                    return testActor;
            }

            try
            {
                var online = PlayerManager.GetOnlinePlayer(actorGuid);
                if (online != null)
                    return online;

                foreach (var p in PlayerManager.GetAllOnline())
                {
                    if (p != null && p.Guid.Full == actorGuid)
                        return p;
                }
            }
            catch { }

            return null;
        }

        private static bool TryConsumeOneTrophyUnit(
            Player actor,
            WorldObject item,
            out WorldObject removedWholeItem,
            out int originalStackSize,
            out string error)
        {
            removedWholeItem = null;
            originalStackSize = item?.StackSize ?? 1;
            error = null;

            if (actor == null || item == null)
            {
                error = "Actor and item required.";
                return false;
            }

            bool wasStacked = originalStackSize > 1;
            if (actor.Session?.Network != null)
            {
                if (wasStacked)
                {
                    if (!actor.TryConsumeFromInventoryWithNetworking(item, 1))
                    {
                        error = $"Failed to consume 1x WCID {item.WeenieClassId} from inventory.";
                        return false;
                    }
                    return true;
                }

                if (!actor.TryRemoveFromInventoryWithNetworking(item.Guid, out removedWholeItem, Player.RemoveFromInventoryAction.GiveItem))
                {
                    error = $"Failed to remove WCID {item.WeenieClassId} from inventory.";
                    return false;
                }
                return true;
            }

            if (wasStacked)
            {
                int nextStack = originalStackSize - 1;
                item.SetStackSize(nextStack);
                if ((item.StackSize ?? 0) != nextStack)
                    item.StackSize = nextStack;
                return true;
            }

            if (!actor.TryRemoveFromInventory(item.Guid, out removedWholeItem))
            {
                error = $"Failed to remove WCID {item.WeenieClassId} from inventory.";
                return false;
            }
            return true;
        }

        private static void RefundOneTrophyUnit(Player actor, WorldObject item, WorldObject removedWholeItem, int originalStackSize)
        {
            if (actor == null || item == null)
                return;

            if (actor.Session?.Network != null)
            {
                if (removedWholeItem != null)
                {
                    if (!actor.TryCreateInInventoryWithNetworking(removedWholeItem))
                        removedWholeItem.Destroy();
                    return;
                }

                WorldObject refundStack = null;
                if (DatabaseManager.World != null)
                {
                    try { refundStack = WorldObjectFactory.CreateNewWorldObject(item.WeenieClassId); }
                    catch { refundStack = null; }
                }
                if (refundStack != null)
                {
                    refundStack.SetStackSize(1);
                    if (!actor.TryCreateInInventoryWithNetworking(refundStack))
                        refundStack.Destroy();
                }
                return;
            }

            if (removedWholeItem != null)
            {
                if (!actor.TryAddToInventory(removedWholeItem, out _, burdenCheck: false))
                {
                    try { removedWholeItem.Destroy(false); } catch (NullReferenceException) { }
                }
                return;
            }

            item.SetStackSize(originalStackSize);
            if ((item.StackSize ?? 0) != originalStackSize)
                item.StackSize = originalStackSize;
        }

        private static bool TryGrantPyrealsToPlayer(Player actor, long totalPyreals, out string error)
        {
            error = null;
            if (actor == null || totalPyreals <= 0)
                return true;

            int neededSlots = (int)((totalPyreals + 24_999L) / 25_000L);
            if (actor.Inventory == null || actor.GetFreeInventorySlots() < neededSlots)
            {
                error = $"Inventory full: need {neededSlots} free slot(s) to receive {totalPyreals:N0}p payout.";
                return false;
            }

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
                    catch (NullReferenceException) { coinGuid = new ObjectGuid(Interlocked.Increment(ref _fallbackCoinGuid)); }

                    var coinWeenie = new ACE.Entity.Models.Weenie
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
                if (actor.Session?.Network != null)
                {
                    inserted = actor.TryCreateInInventoryWithNetworking(coinStack);
                }
                else
                {
                    inserted = actor.TryAddToInventory(coinStack, out _, burdenCheck: false);
                    if (inserted)
                        actor.CoinValue = actor.GetInventoryItemsOfTypeWeenieType(WeenieType.Coin).Sum(c => c.Value ?? 0);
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
                    if (actor.Session?.Network != null)
                        actor.TryConsumeFromInventoryWithNetworking(stack, stack.StackSize ?? 1);
                    else
                    {
                        actor.TryRemoveFromInventory(stack.Guid, out _);
                        try { stack.Destroy(false); } catch (NullReferenceException) { }
                    }
                }
                if (actor.Session?.Network == null)
                    actor.CoinValue = actor.GetInventoryItemsOfTypeWeenieType(WeenieType.Coin).Sum(c => c.Value ?? 0);
                error = "Inventory full: unable to hold Pyreal payout (treasury and trophy refunded).";
                return false;
            }

            return true;
        }

        private static async Task HandleWebSocketAsync(HttpListenerContext ctx, CancellationToken ct)
        {
            EnsureSubscribed();
            HttpListenerWebSocketContext wsCtx;
            try
            {
                wsCtx = await ctx.AcceptWebSocketAsync(null).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                log.Warn($"[AGENT_GATEWAY] WebSocket upgrade failed: {ex.Message}");
                return;
            }

            var ws = wsCtx.WebSocket;
            var id = Guid.NewGuid();
            _wsClients[id] = ws;

            var recvBuf = new byte[1024];
            try
            {
                while (!ct.IsCancellationRequested && ws.State == WebSocketState.Open)
                {
                    var result = await ws.ReceiveAsync(new ArraySegment<byte>(recvBuf), ct).ConfigureAwait(false);
                    if (result.MessageType == WebSocketMessageType.Close)
                    {
                        await ws.CloseAsync(WebSocketCloseStatus.NormalClosure, "Closing", CancellationToken.None).ConfigureAwait(false);
                        break;
                    }
                }
            }
            catch { }
            finally
            {
                _wsClients.TryRemove(id, out _);
                try { ws.Dispose(); } catch { }
            }
        }

        private static void OnSiegeAlertRaised(uint townId, string eventType, string message)
        {
            var normalized = string.IsNullOrWhiteSpace(eventType) ? "siege_alert" : eventType;
            BroadcastAlertPayload(normalized, townId, 0UL, 0u, 0u, message ?? "");
        }

        private static void OnConvoyInterdicted(ulong convoyId, uint interdictorMonarchId, uint originLandblockId)
        {
            var convoy = LogisticsEngine.GetConvoy(convoyId);
            uint townId = convoy?.DestTownId ?? 0u;
            BroadcastAlertPayload("convoy_interdicted", townId, convoyId, interdictorMonarchId, originLandblockId,
                $"Convoy #{convoyId} interdicted by Monarch {interdictorMonarchId}.");
        }

        internal static void BroadcastAlertPayload(
            string alertType,
            uint townId,
            ulong convoyId,
            uint actorMonarchId,
            uint originLandblockId,
            string message)
        {
            if (_wsClients.IsEmpty)
                return;

            var json = JsonSerializer.Serialize(new
            {
                type = alertType,
                @event = alertType,
                alertType,
                townId,
                convoyId,
                actorMonarchId,
                originLandblockId,
                message,
                timestampUtc = DateTime.UtcNow.ToString("O"),
            }, JsonOpts);

            var bytes = Encoding.UTF8.GetBytes(json);
            _ = Task.Run(async () =>
            {
                await _wsSendLock.WaitAsync().ConfigureAwait(false);
                try
                {
                    foreach (var kvp in _wsClients.ToArray())
                    {
                        var ws = kvp.Value;
                        if (ws.State != WebSocketState.Open)
                        {
                            _wsClients.TryRemove(kvp.Key, out _);
                            try { ws.Dispose(); } catch { }
                            continue;
                        }
                        try
                        {
                            await ws.SendAsync(new ArraySegment<byte>(bytes), WebSocketMessageType.Text, true, CancellationToken.None).ConfigureAwait(false);
                        }
                        catch
                        {
                            _wsClients.TryRemove(kvp.Key, out _);
                            try { ws.Dispose(); } catch { }
                        }
                    }
                }
                finally
                {
                    _wsSendLock.Release();
                }
            });
        }

        private static bool TryMatchTownSubRoute(string path, string suffix, out uint townId)
        {
            townId = 0;
            const string prefix = "/api/v1/town/";
            if (!path.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                return false;

            var rest = path[prefix.Length..];
            var slashIdx = rest.IndexOf('/');
            if (slashIdx <= 0)
                return false;

            var idPart = rest[..slashIdx];
            var tailPart = rest[(slashIdx + 1)..];
            return string.Equals(tailPart, suffix, StringComparison.OrdinalIgnoreCase) &&
                   uint.TryParse(idPart, out townId);
        }

        private static async Task WriteJsonAsync(HttpListenerResponse resp, int statusCode, object payload, CancellationToken ct)
        {
            byte[] bytes = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(payload, JsonOpts));
            resp.StatusCode = statusCode;
            resp.KeepAlive = false;
            resp.ContentType = "application/json; charset=utf-8";
            resp.ContentLength64 = bytes.Length;
            await resp.OutputStream.WriteAsync(bytes, 0, bytes.Length, ct).ConfigureAwait(false);
            resp.OutputStream.Close();
        }

        private static string GetJsonString(JsonElement el, string prop, string fallback = "")
            => el.ValueKind == JsonValueKind.Object && el.TryGetProperty(prop, out var v) && v.ValueKind == JsonValueKind.String
                ? (v.GetString() ?? fallback)
                : fallback;

        private static uint GetJsonUInt(JsonElement el, string prop, uint fallback = 0u)
        {
            if (el.ValueKind != JsonValueKind.Object || !el.TryGetProperty(prop, out var v))
                return fallback;
            if (v.ValueKind == JsonValueKind.Number && v.TryGetUInt32(out var r))
                return r;
            if (v.ValueKind == JsonValueKind.String && uint.TryParse(v.GetString(), out var rs))
                return rs;
            return fallback;
        }

        private static ulong GetJsonULong(JsonElement el, string prop, ulong fallback = 0UL)
        {
            if (el.ValueKind != JsonValueKind.Object || !el.TryGetProperty(prop, out var v))
                return fallback;
            if (v.ValueKind == JsonValueKind.Number && v.TryGetUInt64(out var r))
                return r;
            if (v.ValueKind == JsonValueKind.String && ulong.TryParse(v.GetString(), out var rs))
                return rs;
            return fallback;
        }

        private static long GetJsonLong(JsonElement el, string prop, long fallback = 0L)
            => TryGetJsonLong(el, prop) ?? fallback;

        private static long? TryGetJsonLong(JsonElement el, string prop)
        {
            if (el.ValueKind != JsonValueKind.Object || !el.TryGetProperty(prop, out var v))
                return null;
            if (v.ValueKind == JsonValueKind.Number && v.TryGetInt64(out var r))
                return r;
            if (v.ValueKind == JsonValueKind.String && long.TryParse(v.GetString(), out var rs))
                return rs;
            return null;
        }

        private static double GetJsonDouble(JsonElement el, string prop, double fallback = 0.0)
            => TryGetJsonDouble(el, prop) ?? fallback;

        private static double? TryGetJsonDouble(JsonElement el, string prop)
        {
            if (el.ValueKind != JsonValueKind.Object || !el.TryGetProperty(prop, out var v))
                return null;
            if (v.ValueKind == JsonValueKind.Number && v.TryGetDouble(out var r))
                return r;
            return null;
        }

        private static bool TryParseOptionalPositiveFiniteDouble(JsonElement el, string prop, double fallback, out double value)
        {
            value = fallback;
            if (el.ValueKind != JsonValueKind.Object || !el.TryGetProperty(prop, out var v))
                return true;
            if (v.ValueKind != JsonValueKind.Number || !v.TryGetDouble(out value))
                return false;
            return double.IsFinite(value) && value > 0.0;
        }

        private static bool GetJsonBool(JsonElement el, string prop, bool fallback = false)
            => TryGetJsonBool(el, prop) ?? fallback;

        private static bool? TryGetJsonBool(JsonElement el, string prop)
        {
            if (el.ValueKind != JsonValueKind.Object || !el.TryGetProperty(prop, out var v))
                return null;
            return v.ValueKind switch
            {
                JsonValueKind.True => true,
                JsonValueKind.False => false,
                _ => null,
            };
        }
    }
}
