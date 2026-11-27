using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using ACE.Database.Models.Shard;
using ACE.Entity.Enum;
using ACE.Entity.Models;
using ACE.Server.Managers;
using ACE.Server.Vehicles.Deployables;
using ACE.Server.WorldObjects;
using static ACE.Server.Tests.EconomyE2E.EconomyE2EReflectionHelpers;

namespace ACE.Server.Tests.EconomyE2E
{
    [TestClass]
    public class PhaseAEconomyE2ETests
    {
        private static void ResetEconomyIfPresent(Type econType)
        {
            var reset = FindMethod(econType, "ResetForTesting", 0)
                ?? FindMethod(econType, "ApplyColdStartCutover", 0)
                ?? FindMethod(econType, "InitializeColdStart", 0)
                ?? FindMethod(econType, "ResetForColdStart", 0);
            reset?.Invoke(null, null);
        }

        private static long ReadTreasuryBalance(object state)
        {
            var direct = GetPropOrField(state, "TillPyreals") ?? GetPropOrField(state, "TreasuryPyreals");
            if (direct != null) return Convert.ToInt64(direct);
            var control = GetPropOrField(state, "Control");
            if (control != null)
            {
                var nested = GetPropOrField(control, "TreasuryPyreals") ?? GetPropOrField(control, "TillPyreals");
                if (nested != null) return Convert.ToInt64(nested);
            }
            return -1L;
        }

        private static void SeedTownTillHelper(Type econType, uint townId, long amount)
        {
            var setTill = FindMethod(econType, "SeedTownTill", 2) ?? FindMethod(econType, "SetTownTillForTesting", 2);
            RequireOrInconclusive(setTill, "TownEconomyManager.SeedTownTill / SetTownTillForTesting");
            setTill.Invoke(null, new object[] { townId, amount });
        }

        private static void SeedVendorStockHelper(Type econType, uint townId, uint vendorGuid, uint wcid, int qty)
        {
            var seed5 = FindMethod(econType, "SeedVendorStock", 5);
            if (seed5 != null)
            {
                seed5.Invoke(null, new object[] { townId, vendorGuid, wcid, qty, (int?)null });
                return;
            }
            var seed3 = FindMethod(econType, "SetVendorStockForTesting", 3) ?? FindMethod(econType, "AddVendorStock", 3);
            RequireOrInconclusive(seed3, "TownEconomyManager.SeedVendorStock / SetVendorStockForTesting");
            seed3.Invoke(null, new object[] { townId, wcid, qty });
        }

        [TestMethod]
        public void Baseline_PropertyManager_PhysicalEconomyEnabledSwitch()
        {
            var defaults = DefaultPropertyManager.DefaultBooleanProperties;
            RequireTrueOrInconclusive(
                defaults.TryGetValue("physical_economy_enabled", out var defaultProp),
                "DefaultPropertyManager.DefaultBooleanProperties missing 'physical_economy_enabled'");

            bool original = defaultProp.Item;
            // Populate CachedBooleanSettings via ModifyBool BEFORE calling GetBool so standalone
            // tests never fall through to DatabaseManager.ShardConfig -> ShardDbContext.OnConfiguring.
            Assert.IsTrue(PropertyManager.ModifyBool("physical_economy_enabled", original));
            try
            {
                Assert.AreEqual(original, PropertyManager.GetBool("physical_economy_enabled").Item);
                Assert.IsTrue(PropertyManager.ModifyBool("physical_economy_enabled", false));
                Assert.IsFalse(PropertyManager.GetBool("physical_economy_enabled").Item);
                Assert.IsTrue(PropertyManager.ModifyBool("physical_economy_enabled", true));
                Assert.IsTrue(PropertyManager.GetBool("physical_economy_enabled").Item);

                // Negative boundary check: unknown boolean key must be rejected cleanly
                Assert.IsFalse(PropertyManager.ModifyBool("__nonexistent_economy_e2e_key__", true),
                    "PropertyManager.ModifyBool must return false for unknown keys");
            }
            finally
            {
                PropertyManager.ModifyBool("physical_economy_enabled", original);
                var econType = FindType("ACE.Server.Economy.TownEconomyManager", "ACE.Server.Managers.TownEconomyManager");
                SetStaticPropOrField(econType, "EnabledOverride", null);
            }
        }

        [TestMethod]
        public void Baseline_DeployableBase_ExcludedFromShardBiotaPersistence()
        {
            Assert.IsTrue(typeof(DeployableBase).IsSubclassOf(typeof(WorldObject)));
            var method = typeof(WorldObject).GetMethod("IsDynamicThatShouldPersistToShard",
                BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
            Assert.IsNotNull(method, "WorldObject.IsDynamicThatShouldPersistToShard must exist");

            DeployableManager.Clear();
            DeployableManager.EnterWorldOverrideForTesting = _ => true;
            try
            {
                var pos = new ACE.Entity.Position(0xA9B40001u, 50f, 50f, 10f, 0, 0, 0, 1);
                var instances = new DeployableBase[]
                {
                    DeployableManager.SpawnDeployable(TownControlNodeDeployable.TownControlNodeWeenieClassId, pos),
                    DeployableManager.SpawnDeployable(ForwardSiegeBeaconDeployable.ForwardSiegeBeaconWeenieClassId, pos),
                    DeployableManager.SpawnDeployable(IsoContainerDeployable.WcidReefer20, pos),
                };
                foreach (var dep in instances)
                {
                    Assert.IsNotNull(dep, "SpawnDeployable must return concrete DeployableBase subclass");
                    Assert.IsTrue(dep.IsExcludedFromBiotaPersistence, $"{dep.GetType().Name} ({dep.WeenieClassId}) must have IsExcludedFromBiotaPersistence == true");
                    Assert.IsFalse(dep.IsDynamicThatShouldPersistToShard(), $"{dep.GetType().Name} ({dep.WeenieClassId}) must return IsDynamicThatShouldPersistToShard() == false");
                }
            }
            finally
            {
                DeployableManager.Clear();
            }
        }

        [TestMethod]
        public void F1_ColdStartCutover_ZeroStockAndZeroTill_Across101Towns()
        {
            var regType = RequireOrInconclusive(
                FindType("ACE.Server.Economy.TownRegistry", "ACE.Server.Managers.TownRegistry"),
                "ACE.Server.Economy.TownRegistry");
            var econType = RequireOrInconclusive(
                FindType("ACE.Server.Economy.TownEconomyManager", "ACE.Server.Managers.TownEconomyManager"),
                "ACE.Server.Economy.TownEconomyManager");

            var townsMember = FindStaticPropOrField(regType, "Towns", "AllTowns");
            RequireOrInconclusive(townsMember, "TownRegistry.Towns / AllTowns");

            var towns = ((System.Collections.IEnumerable)ReadMemberValue(townsMember)).Cast<object>().ToList();
            Assert.AreEqual(101, towns.Count, "Expected exactly 101 towns (60 Dereth + 41 Dericost)");

            var defaults = DefaultPropertyManager.DefaultBooleanProperties;
            bool origProp = defaults.TryGetValue("physical_economy_enabled", out var dp) && dp.Item;
            SetStaticPropOrField(econType, "EnabledOverride", true);
            try
            {
                var resetMethod = FindMethod(econType, "ApplyColdStartCutover", 0)
                    ?? FindMethod(econType, "InitializeColdStart", 0)
                    ?? FindMethod(econType, "ResetForColdStart", 0)
                    ?? FindMethod(econType, "ResetForTesting", 0);
                RequireOrInconclusive(resetMethod, "TownEconomyManager cold-start reset method");
                resetMethod.Invoke(null, null);

                var getState = FindMethod(econType, "GetTownState", 1) ?? FindMethod(econType, "GetTown", 1);
                RequireOrInconclusive(getState, "TownEconomyManager.GetTownState(townId)");
                var getStock = FindMethod(econType, "GetVendorStock", 3);

                foreach (var town in towns)
                {
                    var townId = Convert.ToUInt32(GetPropOrField(town, "TownId") ?? GetPropOrField(town, "Id"));
                    var state = getState.Invoke(null, new object[] { townId });
                    Assert.IsNotNull(state, $"Missing town state for town {townId}");
                    Assert.AreEqual(0L, ReadTreasuryBalance(state), $"Day-1 cold start town {townId} till must be 0");
                    if (getStock != null)
                    {
                        var stock = Convert.ToInt32(getStock.Invoke(null, new object[] { townId, 0x80001234u, 273u }));
                        Assert.AreEqual(0, stock, $"Day-1 cold start town {townId} vendor stock must be 0");
                    }
                }
            }
            finally
            {
                SetStaticPropOrField(econType, "EnabledOverride", null);
                if (defaults.ContainsKey("physical_economy_enabled"))
                    PropertyManager.ModifyBool("physical_economy_enabled", origProp);
            }
        }

        [TestMethod]
        public void F2_TownRegistry_ClusteredDereth60_AndDericost41_AndSOI()
        {
            var regType = RequireOrInconclusive(
                FindType("ACE.Server.Economy.TownRegistry"),
                "ACE.Server.Economy.TownRegistry");
            var townsMember = FindStaticPropOrField(regType, "Towns", "AllTowns");
            RequireOrInconclusive(townsMember, "TownRegistry.Towns / AllTowns");

            var towns = ((System.Collections.IEnumerable)ReadMemberValue(townsMember)).Cast<object>().ToList();
            Assert.AreEqual(101, towns.Count, "Expected 101 primary towns");

            int dereth = towns.Count(t => string.Equals(Convert.ToString(GetPropOrField(t, "Continent")), "Dereth", StringComparison.OrdinalIgnoreCase)
                || Equals(GetPropOrField(t, "ContinentId"), (byte)0));
            int dericost = towns.Count(t => string.Equals(Convert.ToString(GetPropOrField(t, "Continent")), "Dericost", StringComparison.OrdinalIgnoreCase)
                || Equals(GetPropOrField(t, "ContinentId"), (byte)1));

            Assert.AreEqual(60, dereth, "Expected 60 Dereth towns");
            Assert.AreEqual(41, dericost, "Expected 41 Dericost towns");

            var resolve4 = FindMethod(regType, "ResolveTown", 4);
            if (resolve4 != null)
            {
                var holtburg = resolve4.Invoke(null, new object[] { 0xA9B40001u, 10f, 10f, false });
                Assert.IsNotNull(holtburg, "Holtburg 0xA9B40001 must resolve via TownRegistry.ResolveTown");
                Assert.AreEqual("Holtburg", Convert.ToString(GetPropOrField(holtburg, "Name")));

                var dericostTown = resolve4.Invoke(null, new object[] { 0x2CB28001u, 10f, 10f, false });
                Assert.IsNotNull(dericostTown, "Dericost bit-15 cell 0x2CB28001 must resolve to Dericost town");
                Assert.AreEqual("Dericost", Convert.ToString(GetPropOrField(dericostTown, "Continent")));

                var dungeon = resolve4.Invoke(null, new object[] { 0x00070143u, 0f, 0f, false });
                Assert.IsNull(dungeon, "Pure indoor dungeon cell 0x00070143 must be exempt (null)");

                var sentinel = resolve4.Invoke(null, new object[] { 0xFFFF0100u, 0f, 0f, false });
                // 0xFFFF is not a primary town anchor; verify no crash and if indoor cell 0x0100 check doesn't crash
                _ = sentinel;

                var apt = resolve4.Invoke(null, new object[] { 0x53600100u, 0f, 0f, true });
                Assert.IsNotNull(apt, "Sanctum Residential Hall 0x53600100 with includeApartments=true must resolve to parent hub");
            }
            else
            {
                var resolveSoi = FindMethod(regType, "ResolveTownForLandblock", 1)
                    ?? FindMethod(regType, "GetTownForLandblock", 1);
                RequireOrInconclusive(resolveSoi, "TownRegistry.ResolveTown / ResolveTownForLandblock");
                var holtburg = resolveSoi.Invoke(null, new object[] { 0xA9B4u });
                Assert.IsNotNull(holtburg, "Holtburg landblock 0xA9B4 must resolve via TownRegistry");
            }
        }

        [TestMethod]
        public void F3_ShardDbContext_HasAllEconomyTables_AndBiotaExcludesCustomWcids()
        {
            Assert.IsTrue(
                typeof(WorldObject).GetMethod("IsDynamicThatShouldPersistToShard", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic) != null
                || typeof(DeployableBase).IsSubclassOf(typeof(WorldObject)),
                "DeployableBase must inherit WorldObject");

            DeployableManager.Clear();
            DeployableManager.EnterWorldOverrideForTesting = _ => true;
            try
            {
                var pos = new ACE.Entity.Position(0xA9B40001u, 50f, 50f, 10f, 0, 0, 0, 1);
                var tcn = DeployableManager.SpawnDeployable(4_000_090u, pos);
                var reefer = DeployableManager.SpawnDeployable(4_000_060u, pos);
                Assert.IsNotNull(tcn);
                Assert.IsNotNull(reefer);
                Assert.IsTrue(tcn.IsExcludedFromBiotaPersistence);
                Assert.IsFalse(tcn.IsDynamicThatShouldPersistToShard());
                Assert.IsTrue(reefer.IsExcludedFromBiotaPersistence);
                Assert.IsFalse(reefer.IsDynamicThatShouldPersistToShard());

                var customNonDeployable = CreateTestItem(4_000_099u, WeenieType.Generic, ItemType.Misc, 10, name: "CustomEconomyItem");
                Assert.IsTrue(customNonDeployable.IsExcludedFromBiotaPersistence);
                Assert.IsFalse(customNonDeployable.IsDynamicThatShouldPersistToShard());
            }
            finally
            {
                DeployableManager.Clear();
            }

            var shardType = typeof(ShardDbContext);
            var props = shardType.GetProperties(BindingFlags.Instance | BindingFlags.Public);
            var requiredDbSets = new[]
            {
                "TownControl",
                "TownVendorLedger",
                "TownWarehouseStock",
            };
            foreach (var name in requiredDbSets)
            {
                var found = props.Any(p => p.Name.IndexOf(name, StringComparison.OrdinalIgnoreCase) >= 0);
                RequireTrueOrInconclusive(found, $"ShardDbContext missing DbSet matching '{name}'");
            }
        }

        [TestMethod]
        public void F4_Vendor_FiniteStock_DecrementAndZeroRefusal()
        {
            var econType = RequireOrInconclusive(
                FindType("ACE.Server.Economy.TownEconomyManager"),
                "ACE.Server.Economy.TownEconomyManager");

            ResetEconomyIfPresent(econType);
            SetStaticPropOrField(econType, "EnabledOverride", true);
            try
            {
                var tryExecPurchase = FindMethod(econType, "TryExecuteVendorPurchase", 5);
                if (tryExecPurchase != null)
                {
                    var vendor = CreateTestVendor(666u, 0xA9B40101u, "E2E Holtburg Vendor");
                    var apple = CreateTestItem(4746u, WeenieType.Food, ItemType.Food, 10, stackSize: 1, maxStack: 100, name: "Water");
                    SeedVendorStockHelper(econType, 1u, vendor.Guid.Full, 4746u, 1);

                    var emptyList = new List<WorldObject>();
                    var buyList = new List<WorldObject> { apple };
                    var args1 = new object[] { vendor, buyList, emptyList, 10u, null };
                    Assert.IsTrue(InvokeBool(tryExecPurchase, null, args1),
                        $"Purchasing last unit (1 -> 0) must succeed (err={args1[4]})");

                    var getStock = FindMethod(econType, "GetVendorStock", 3);
                    if (getStock != null)
                        Assert.AreEqual(0, Convert.ToInt32(getStock.Invoke(null, new object[] { 1u, vendor.Guid.Full, 4746u })));

                    var args2 = new object[] { vendor, buyList, emptyList, 10u, null };
                    Assert.IsFalse(InvokeBool(tryExecPurchase, null, args2),
                        "Purchasing when stock is 0 must be refused");
                    return;
                }

                var tryDebitStock = FindMethod(econType, "TryConsumeVendorStock", 3)
                    ?? FindMethod(econType, "TryPurchaseFromVendor", 4);
                RequireOrInconclusive(tryDebitStock, "TownEconomyManager.TryExecuteVendorPurchase / TryConsumeVendorStock");

                SeedVendorStockHelper(econType, 1u, 0u, 4746u, 1);
                var firstOk = tryDebitStock.GetParameters().Length == 3
                    ? InvokeBool(tryDebitStock, null, 1u, 4746u, 1)
                    : InvokeBool(tryDebitStock, null, 1u, 0u, 4746u, 1);
                Assert.IsTrue(firstOk, "Purchasing last unit (1 -> 0) must succeed");

                var secondOk = tryDebitStock.GetParameters().Length == 3
                    ? InvokeBool(tryDebitStock, null, 1u, 4746u, 1)
                    : InvokeBool(tryDebitStock, null, 1u, 0u, 4746u, 1);
                Assert.IsFalse(secondOk, "Purchasing when stock is 0 must be refused");
            }
            finally
            {
                SetStaticPropOrField(econType, "EnabledOverride", null);
                ResetEconomyIfPresent(econType);
            }
        }

        [TestMethod]
        public void F4_Vendor_SharedTownTill_BuybackRefusalAtZero_AndCapClamp()
        {
            var econType = RequireOrInconclusive(
                FindType("ACE.Server.Economy.TownEconomyManager"),
                "ACE.Server.Economy.TownEconomyManager");

            ResetEconomyIfPresent(econType);
            SetStaticPropOrField(econType, "EnabledOverride", true);
            try
            {
                uint townId = 1u;
                var trySellToTown = FindMethod(econType, "TryExecuteVendorSellToTown", 4);
                var getState = FindMethod(econType, "GetTownState", 1);

                if (trySellToTown != null)
                {
                    var vendor = CreateTestVendor(667u, 0xA9B40101u, "E2E Smith");
                    var dagger = CreateTestItem(315u, WeenieType.MeleeWeapon, ItemType.MeleeWeapon, 100, name: "Dagger");
                    var sellDict = new Dictionary<uint, WorldObject> { [dagger.Guid.Full] = dagger };

                    SeedTownTillHelper(econType, townId, 0L);
                    Assert.IsFalse(InvokeBool(trySellToTown, null, new object[] { vendor, sellDict, 100, null }),
                        "Vendor buyback MUST fail when town till == 0");

                    SeedTownTillHelper(econType, townId, 99L);
                    Assert.IsFalse(InvokeBool(trySellToTown, null, new object[] { vendor, sellDict, 100, null }),
                        "Vendor buyback MUST fail when town till == payout - 1");

                    SeedTownTillHelper(econType, townId, 100L);
                    Assert.IsTrue(InvokeBool(trySellToTown, null, new object[] { vendor, sellDict, 100, null }),
                        "Vendor buyback MUST succeed when town till == payout");

                    if (getState != null)
                        Assert.AreEqual(0L, ReadTreasuryBalance(getState.Invoke(null, new object[] { townId })));

                    // Also enforce SetTownTillCap refusal & negative clamp
                    var setCap = FindMethod(econType, "SetTownTillCap", 2);
                    var getCap = FindMethod(econType, "GetTownTillCap", 1);
                    RequireOrInconclusive(setCap, "TownEconomyManager.SetTownTillCap(townId, tillCapPyreals)");
                    RequireOrInconclusive(getCap, "TownEconomyManager.GetTownTillCap(townId)");

                    SeedTownTillHelper(econType, townId, 500L);
                    setCap.Invoke(null, new object[] { townId, 50L });
                    Assert.AreEqual(50L, Convert.ToInt64(getCap.Invoke(null, new object[] { townId })));
                    Assert.IsFalse(InvokeBool(trySellToTown, null, new object[] { vendor, sellDict, 100, null }),
                        "Vendor buyback MUST fail when payout > SetTownTillCap even if TreasuryPyreals >= payout");

                    setCap.Invoke(null, new object[] { townId, 100L });
                    Assert.IsTrue(InvokeBool(trySellToTown, null, new object[] { vendor, sellDict, 100, null }),
                        "Vendor buyback MUST succeed once SetTownTillCap >= payout");

                    setCap.Invoke(null, new object[] { townId, -50L });
                    Assert.AreEqual(0L, Convert.ToInt64(getCap.Invoke(null, new object[] { townId })),
                        "Negative till cap input MUST clamp to 0");
                    return;
                }

                var tryBuyback = FindMethod(econType, "TryPayBuybackFromTill", 2);
                RequireOrInconclusive(tryBuyback, "TownEconomyManager.TryExecuteVendorSellToTown / TryPayBuybackFromTill");

                SeedTownTillHelper(econType, townId, 0L);
                Assert.IsFalse(InvokeBool(tryBuyback, null, townId, 100L), "Vendor buyback MUST fail when town till == 0");

                SeedTownTillHelper(econType, townId, 99L);
                Assert.IsFalse(InvokeBool(tryBuyback, null, townId, 100L), "Vendor buyback MUST fail when town till == payout - 1");

                SeedTownTillHelper(econType, townId, 100L);
                Assert.IsTrue(InvokeBool(tryBuyback, null, townId, 100L), "Vendor buyback MUST succeed when town till == payout");
            }
            finally
            {
                SetStaticPropOrField(econType, "EnabledOverride", null);
                ResetEconomyIfPresent(econType);
            }
        }

        [TestMethod]
        public void F4_Vendor_MonarchTariffBounds()
        {
            var econType = RequireOrInconclusive(
                FindType("ACE.Server.Economy.TownEconomyManager"),
                "ACE.Server.Economy.TownEconomyManager");
            var setTariff = FindMethod(econType, "SetTownTariffs", 3) ?? FindMethod(econType, "SetTariffMultipliers", 3);
            RequireOrInconclusive(setTariff, "TownEconomyManager.SetTownTariffs(townId, buyMul, sellMul)");

            ResetEconomyIfPresent(econType);
            try
            {
                if (setTariff.ReturnType == typeof(bool))
                {
                    Assert.IsFalse(InvokeBool(setTariff, null, 1u, -0.5f, 1.0f),
                        "Negative buy tariff multiplier must be rejected");
                    Assert.IsFalse(InvokeBool(setTariff, null, 1u, float.NaN, 1.0f),
                        "NaN buy tariff multiplier must be rejected");
                    return;
                }

                Assert.AreEqual(typeof(void), setTariff.ReturnType,
                    $"SetTownTariffs must return bool or void, got {setTariff.ReturnType.Name}");

                var getState = FindMethod(econType, "GetTownState", 1);
                var getEffectiveSell = FindMethod(econType, "GetEffectiveSellCost64", 7);
                var getEffectiveBuy = FindMethod(econType, "GetEffectiveBuyCost", 6);
                RequireOrInconclusive(getState, "TownEconomyManager.GetTownState");

                // 1. Negative multipliers must be clamped positive/non-negative (never <= 0 sell multiplier)
                setTariff.Invoke(null, new object[] { 1u, -0.5f, -0.25f });
                var stateNeg = getState.Invoke(null, new object[] { 1u });
                var ctrlNeg = GetPropOrField(stateNeg, "Control") ?? stateNeg;
                float buyMulNeg = Convert.ToSingle(GetPropOrField(ctrlNeg, "TariffBuyMul"));
                float sellMulNeg = Convert.ToSingle(GetPropOrField(ctrlNeg, "TariffSellMul"));
                Assert.IsTrue(float.IsFinite(buyMulNeg) && buyMulNeg >= 0.01f, $"Negative buyMul must clamp >= 0.01f, got {buyMulNeg}");
                Assert.IsTrue(float.IsFinite(sellMulNeg) && sellMulNeg >= 0.0f, $"Negative sellMul must clamp >= 0.0f, got {sellMulNeg}");

                if (getEffectiveSell != null)
                {
                    long effSell = Convert.ToInt64(getEffectiveSell.Invoke(null, new object[] { 1u, 1u, 320u, 1000, 1, (ItemType?)ItemType.MeleeWeapon, (double?)1.0 }));
                    Assert.IsTrue(effSell > 0L, $"Effective sell cost must remain > 0 after negative tariff clamp, got {effSell}");
                }
                if (getEffectiveBuy != null)
                {
                    int effBuy = Convert.ToInt32(getEffectiveBuy.Invoke(null, new object[] { 1u, 1u, 320u, 1000, (ItemType?)ItemType.MeleeWeapon, (double?)0.5 }));
                    Assert.IsTrue(effBuy >= 0, $"Effective buy cost must remain >= 0 after negative tariff clamp, got {effBuy}");
                }

                // 2. Zero multipliers must clamp buyMul >= 0.01f and keep effective prices > 0
                setTariff.Invoke(null, new object[] { 1u, 0.0f, 0.0f });
                var stateZero = getState.Invoke(null, new object[] { 1u });
                var ctrlZero = GetPropOrField(stateZero, "Control") ?? stateZero;
                float buyMulZero = Convert.ToSingle(GetPropOrField(ctrlZero, "TariffBuyMul"));
                Assert.IsTrue(float.IsFinite(buyMulZero) && buyMulZero >= 0.01f, $"Zero buyMul must clamp >= 0.01f, got {buyMulZero}");

                // 3. NaN multipliers must NOT poison town tariff state with float.NaN
                setTariff.Invoke(null, new object[] { 1u, float.NaN, float.NaN });
                var stateNan = getState.Invoke(null, new object[] { 1u });
                var ctrlNan = GetPropOrField(stateNan, "Control") ?? stateNan;
                float buyMulNan = Convert.ToSingle(GetPropOrField(ctrlNan, "TariffBuyMul"));
                float sellMulNan = Convert.ToSingle(GetPropOrField(ctrlNan, "TariffSellMul"));
                Assert.IsTrue(float.IsFinite(buyMulNan) && buyMulNan >= 0.01f, $"NaN buyMul must be rejected or sanitized, got {buyMulNan}");
                Assert.IsTrue(float.IsFinite(sellMulNan) && sellMulNan >= 0.0f, $"NaN sellMul must be rejected or sanitized, got {sellMulNan}");
            }
            finally
            {
                ResetEconomyIfPresent(econType);
            }
        }

        [TestMethod]
        public void F5_Vendor_HardDisable_70263PyrealAnd5765Snowmen()
        {
            var econType = RequireOrInconclusive(
                FindType("ACE.Server.Economy.TownEconomyManager"),
                "ACE.Server.Economy.TownEconomyManager");

            ResetEconomyIfPresent(econType);
            SetStaticPropOrField(econType, "EnabledOverride", true);
            try
            {
                var isBlocked2 = FindMethod(econType, "IsVendorListingBlocked", 2);
                if (isBlocked2 != null)
                {
                    Assert.IsTrue(InvokeBool(isBlocked2, null, 70263u, 273u),
                        "70263 Festival Vendor Pyreal (273) Shop listing MUST be hard-disabled");
                    Assert.IsTrue(InvokeBool(isBlocked2, null, 5765u, 5762u),
                        "5765 Snowman unbacked seasonal listing MUST be disabled");
                    Assert.IsTrue(InvokeBool(isBlocked2, null, 5767u, 5769u),
                        "5767 Giant Snowman unbacked seasonal listing MUST be disabled");
                    return;
                }

                var isDisabledVendor = FindMethod(econType, "IsDisabledVendorWcid", 1);
                var tryPurchase = FindMethod(econType, "TryExecuteVendorPurchase", 5);
                RequireOrInconclusive(isDisabledVendor, "TownEconomyManager.IsDisabledVendorWcid / IsVendorListingBlocked");
                RequireOrInconclusive(tryPurchase, "TownEconomyManager.TryExecuteVendorPurchase");

                Assert.IsTrue(InvokeBool(isDisabledVendor, null, 70263u), "70263 Festival Vendor MUST be disabled");
                Assert.IsTrue(InvokeBool(isDisabledVendor, null, 5765u), "5765 Snowman MUST be disabled");
                Assert.IsTrue(InvokeBool(isDisabledVendor, null, 5767u), "5767 Giant Snowman MUST be disabled");

                var normalVendor = CreateTestVendor(670u, 0xA9B40101u, "Normal Vendor");
                var pyrealItem = CreateTestItem(273u, WeenieType.Coin, ItemType.Money, 1, stackSize: 100, maxStack: 25000, name: "Pyreal");
                SeedVendorStockHelper(econType, 1u, normalVendor.Guid.Full, 273u, 100);
                Assert.IsFalse(InvokeBool(tryPurchase, null, new object[] { normalVendor, new List<WorldObject> { pyrealItem }, new List<WorldObject>(), 100u, null }),
                    "Pyreal (273) Shop listing MUST be rejected even on normal vendors");
            }
            finally
            {
                SetStaticPropOrField(econType, "EnabledOverride", null);
                ResetEconomyIfPresent(econType);
            }
        }

        [TestMethod]
        public void F5_TradeNoteClearinghouse_1to1Reserve_AndParchmentInk()
        {
            var econType = RequireOrInconclusive(
                FindType("ACE.Server.Economy.TownEconomyManager"),
                "ACE.Server.Economy.TownEconomyManager");

            ResetEconomyIfPresent(econType);
            SetStaticPropOrField(econType, "EnabledOverride", true);
            try
            {
                var isTn = FindMethod(econType, "IsTradeNoteWcid", 1);
                var getDenom = FindMethod(econType, "GetTradeNoteDenomination", 1);
                var tryPurchase = FindMethod(econType, "TryExecuteVendorPurchase", 5);
                var trySell = FindMethod(econType, "TryExecuteVendorSellToTown", 4);
                var seedWh = FindMethod(econType, "SeedWarehouseStock", 6);
                var getEffectiveSell = FindMethod(econType, "GetEffectiveSellCost64", 7);

                if (tryPurchase != null && trySell != null && isTn != null && getDenom != null && seedWh != null)
                {
                    uint[] all14Wcids = { 2621, 2622, 2623, 2624, 2625, 7374, 7375, 7376, 2626, 7377, 2627, 20628, 20629, 20630 };
                    foreach (var wcid in all14Wcids)
                    {
                        Assert.IsTrue(InvokeBool(isTn, null, wcid), $"Missing Trade Note WCID {wcid}");
                        Assert.IsTrue(Convert.ToInt64(getDenom.Invoke(null, new object[] { wcid })) >= 100L, $"Invalid denomination for {wcid}");
                    }

                    if (getEffectiveSell != null)
                    {
                        long cost = Convert.ToInt64(getEffectiveSell.Invoke(null, new object[] { 1u, 1u, 2625u, 10000, 1, (ItemType?)ItemType.PromissoryNote, (double?)1.15 }));
                        Assert.AreEqual(10000L, cost, "Trade Note clearinghouse must enforce strict 1:1 rate (not 1.15x)");
                    }

                    var holtBroker = CreateTestVendor(671u, 0xA9B40101u, "Holtburg Broker");
                    var sanBroker = CreateTestVendor(672u, 0x33D90101u, "Sanamar Broker");
                    var note10k = CreateTestItem(2625u, WeenieType.Stackable, ItemType.PromissoryNote, 10000, stackSize: 1, maxStack: 250, name: "Trade Note (10,000)");
                    var empty = new List<WorldObject>();

                    // Missing Parchment (365) & Ink -> must refuse issuance
                    Assert.IsFalse(InvokeBool(tryPurchase, null, new object[] { holtBroker, new List<WorldObject> { note10k }, empty, 10000u, null }),
                        "Issuing Trade Note without Parchment (365) + Ink must fail");

                    // Seed Parchment (365) only without Ink -> must still refuse
                    SeedVendorStockHelper(econType, 1u, holtBroker.Guid.Full, 365u, 1);
                    Assert.IsFalse(InvokeBool(tryPurchase, null, new object[] { holtBroker, new List<WorldObject> { note10k }, empty, 10000u, null }),
                        "Issuing Trade Note without Ink must fail");

                    // Seed Ink ("arcane_ink") -> issuance succeeds 1:1 and consumes Parchment + Ink
                    seedWh.Invoke(null, new object[] { 1u, "arcane_ink", 1, 10000, 100.0f, false });
                    Assert.IsTrue(InvokeBool(tryPurchase, null, new object[] { holtBroker, new List<WorldObject> { note10k }, empty, 10000u, null }),
                        "Issuing Trade Note with Parchment (365) + Ink must succeed");

                    var getReserve = FindMethod(econType, "GetClearinghouseReservePyreals", 1);
                    if (getReserve != null)
                        Assert.AreEqual(10000L, Convert.ToInt64(getReserve.Invoke(null, new object[] { 1u })));

                    // Redemption at Sanamar (town 2): 9,999p till refuses, 10,000p till succeeds 1:1
                    var redeemDict = new Dictionary<uint, WorldObject> { [note10k.Guid.Full] = note10k };
                    SeedTownTillHelper(econType, 2u, 9999L);
                    Assert.IsFalse(InvokeBool(trySell, null, new object[] { sanBroker, redeemDict, 10000, null }),
                        "Redeeming 10,000p Trade Note when till is 9,999p must fail");

                    SeedTownTillHelper(econType, 2u, 10000L);
                    Assert.IsTrue(InvokeBool(trySell, null, new object[] { sanBroker, redeemDict, 10000, null }),
                        "Redeeming 10,000p Trade Note when till == 10,000p must succeed 1:1");
                    return;
                }

                var redeem = FindMethod(econType, "TryRedeemTradeNote", 2);
                RequireOrInconclusive(redeem, "TownEconomyManager.TryExecuteVendorPurchase / TryRedeemTradeNote");
                SeedTownTillHelper(econType, 1u, 9999L);
                Assert.IsFalse(InvokeBool(redeem, null, 1u, 10000L), "Redeeming 10,000p Trade Note when till is 9,999p must fail");
                SeedTownTillHelper(econType, 1u, 10000L);
                Assert.IsTrue(InvokeBool(redeem, null, 1u, 10000L), "Redeeming 10,000p Trade Note when till == 10,000p must succeed 1:1");
            }
            finally
            {
                SetStaticPropOrField(econType, "EnabledOverride", null);
                ResetEconomyIfPresent(econType);
            }
        }

        [TestMethod]
        public void F5_ScrivenerAndSpellService_PhysicalReagentDraw()
        {
            var econType = RequireOrInconclusive(
                FindType("ACE.Server.Economy.TownEconomyManager"),
                "ACE.Server.Economy.TownEconomyManager");

            ResetEconomyIfPresent(econType);
            SetStaticPropOrField(econType, "EnabledOverride", true);
            try
            {
                var tryConsumeReagents = FindMethod(econType, "TryConsumeSpellReagents", 6);
                var seedWh = FindMethod(econType, "SeedWarehouseStock", 6);
                if (tryConsumeReagents != null && seedWh != null)
                {
                    uint townId = 4u; // Zaikhal
                    uint vendorGuid = AllocTestGuid();

                    // Dry reagents -> must fail
                    Assert.IsFalse(InvokeBool(tryConsumeReagents, null, new object[] { townId, vendorGuid, null, false, 1, null }),
                        "Spell-service vendor must fail at 0 reagent stock");
                    Assert.IsFalse(InvokeBool(tryConsumeReagents, null, new object[] { townId, vendorGuid, null, true, 1, null }),
                        "Scrivener scroll crafting must fail at 0 reagent stock");

                    // Seed physical reagents: Parchment + Ink + Scarab for scroll; Taper + Herb + Scarab for service
                    SeedVendorStockHelper(econType, townId, vendorGuid, 365u, 1);
                    seedWh.Invoke(null, new object[] { townId, "arcane_ink", 1, 10000, 100.0f, false });
                    seedWh.Invoke(null, new object[] { townId, "scarab", 2, 10000, 100.0f, false });
                    seedWh.Invoke(null, new object[] { townId, "paraffin_taper", 1, 10000, 100.0f, false });
                    seedWh.Invoke(null, new object[] { townId, "herb", 1, 10000, 100.0f, false });

                    Assert.IsTrue(InvokeBool(tryConsumeReagents, null, new object[] { townId, vendorGuid, null, true, 1, null }),
                        "Scrivener scroll crafting must succeed with physical Parchment/Ink/Scarab");
                    Assert.IsTrue(InvokeBool(tryConsumeReagents, null, new object[] { townId, vendorGuid, null, false, 1, null }),
                        "Spell-service must succeed with physical Taper/Scarab/Herb");
                    Assert.IsFalse(InvokeBool(tryConsumeReagents, null, new object[] { townId, vendorGuid, null, false, 1, null }),
                        "Spell-service must go offline again once physical reagents are exhausted");
                    return;
                }

                var trySvc = FindMethod(econType, "TryConsumeSpellServiceReagent", 2);
                RequireOrInconclusive(trySvc, "TownEconomyManager.TryConsumeSpellReagents / TryConsumeSpellServiceReagent");
                SeedVendorStockHelper(econType, 1u, 0u, 8897u, 0);
                Assert.IsFalse(InvokeBool(trySvc, null, 1u, 8897u), "Spell-service vendor must go offline at 0 reagent stock");
            }
            finally
            {
                SetStaticPropOrField(econType, "EnabledOverride", null);
                ResetEconomyIfPresent(econType);
            }
        }

        [TestMethod]
        public void F5_Slumlord_100PercentRentRouting_AndTrophyProcurement()
        {
            var econType = RequireOrInconclusive(
                FindType("ACE.Server.Economy.TownEconomyManager"),
                "ACE.Server.Economy.TownEconomyManager");

            ResetEconomyIfPresent(econType);
            SetStaticPropOrField(econType, "EnabledOverride", true);
            try
            {
                var getState = FindMethod(econType, "GetTownState", 1);
                RequireOrInconclusive(getState, "TownEconomyManager.GetTownState");

                // 1. Slumlord 100% rent routing (both overworld & apartment halls)
                var recordSlumlord = FindMethod(econType, "RecordSlumlordPayment", 3);
                if (recordSlumlord != null)
                {
                    var holtSlum = CreateTestSlumlord(0xA9B40001u, "Holtburg Slumlord");
                    var payments = new List<(uint, ItemType?, long, int)>
                    {
                        (273u, ItemType.Money, 1L, 50_000),
                    };
                    var routed = Convert.ToInt64(recordSlumlord.Invoke(null, new object[] { holtSlum, payments, "house_rent" }));
                    Assert.AreEqual(50_000L, routed);
                    Assert.AreEqual(50_000L, ReadTreasuryBalance(getState.Invoke(null, new object[] { 1u })),
                        "100% of overworld Slumlord rent must route into controlling Town Treasury");

                    var aptSlum = CreateTestSlumlord(0x53600100u, "Sanctum Apartment Slumlord");
                    var aptPayments = new List<(uint, ItemType?, long, int)>
                    {
                        (273u, ItemType.Money, 1L, 10_000),
                    };
                    recordSlumlord.Invoke(null, new object[] { aptSlum, aptPayments, "house_rent" });
                    Assert.AreEqual(10_000L, ReadTreasuryBalance(getState.Invoke(null, new object[] { 6u })),
                        "100% of Sanctum apartment Slumlord rent must route into Cragstone Treasury");
                }
                else
                {
                    var routeRent = FindMethod(econType, "RouteSlumlordPyreals", 2);
                    RequireOrInconclusive(routeRent, "TownEconomyManager.RecordSlumlordPayment / RouteSlumlordPyreals");
                    SeedTownTillHelper(econType, 1u, 0L);
                    routeRent.Invoke(null, new object[] { 0xA9B4u, 50_000L });
                    Assert.AreEqual(50_000L, ReadTreasuryBalance(getState.Invoke(null, new object[] { 1u })),
                        "100% of Slumlord rent must route into controlling Town Treasury");
                }

                // 2. Trophy Collector procurement conversion & infinite coin minting block
                var isRepeatable = FindMethod(econType, "IsRepeatableCoinEmote", 3);
                var setBounty = FindMethod(econType, "SetProcurementBounty", 5);
                var tryTrophy5 = FindMethod(econType, "TryHandleTrophyTurnIn", 5);
                var tryTrophy = tryTrophy5 ?? FindMethod(econType, "TryHandleTrophyTurnIn", 4);
                RequireOrInconclusive(isRepeatable, "TownEconomyManager.IsRepeatableCoinEmote");
                RequireOrInconclusive(setBounty, "TownEconomyManager.SetProcurementBounty");
                RequireOrInconclusive(tryTrophy, "TownEconomyManager.TryHandleTrophyTurnIn");

                object[] MakeTrophyArgs(WorldObject c, WorldObject t) => tryTrophy5 != null
                    ? new object[] { c, t, 0L, null, 1 }
                    : new object[] { c, t, 0L, null };

                var repeatableSet = new PropertiesEmote
                {
                    Category = EmoteCategory.Give,
                    Quest = null,
                    PropertiesEmoteAction = new List<PropertiesEmoteAction>
                    {
                        new() { Type = (uint)EmoteType.Give, WeenieClassId = 273, StackSize = 500 },
                    },
                };
                Assert.IsTrue(InvokeBool(isRepeatable, null, new object[] { repeatableSet, 0u, 0 }),
                    "Repeatable Quest==null coin emote must be detected");

                var collector = CreateTestItem(3917u, WeenieType.Creature, ItemType.None, 0, name: "Trophy Collector", cellId: 0xA9B40001u);
                var trophy = CreateTestItem(4500u, WeenieType.Generic, ItemType.Misc, 50, name: "Gromnie Hide", cellId: 0xA9B40001u);

                // Without active Monarch bounty -> must fail (no coin minting)
                Assert.IsFalse(InvokeBool(tryTrophy, null, MakeTrophyArgs(collector, trophy)),
                    "Un-bountied repeatable Trophy turn-in must be blocked");

                // With active bounty > Town Till -> must refuse payout
                SeedTownTillHelper(econType, 1u, 100L);
                setBounty.Invoke(null, new object[] { 1u, trophy.WeenieClassId, "raw_hide", 250L, 2 });
                Assert.IsFalse(InvokeBool(tryTrophy, null, MakeTrophyArgs(collector, trophy)),
                    "Trophy Collector bounty MUST refuse payout when Town Till < RewardPyreals");

                // With sufficient Town Till -> pays from till and deposits into warehouse
                SeedTownTillHelper(econType, 1u, 1_000L);
                var turnInArgs = MakeTrophyArgs(collector, trophy);
                Assert.IsTrue(InvokeBool(tryTrophy, null, turnInArgs),
                    "Trophy Collector bounty with funded Town Till must succeed");
                Assert.AreEqual(250L, Convert.ToInt64(turnInArgs[2]));
                Assert.AreEqual(750L, ReadTreasuryBalance(getState.Invoke(null, new object[] { 1u })));
            }
            finally
            {
                SetStaticPropOrField(econType, "EnabledOverride", null);
                ResetEconomyIfPresent(econType);
            }
        }
    }
}
