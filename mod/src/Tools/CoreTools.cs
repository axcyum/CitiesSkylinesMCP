using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using ColossalFramework;
using UnityEngine;

namespace CitiesSkylinesMCP
{
    /// <summary>Status, simulation control, economy and city statistics.</summary>
    public static class CoreTools
    {
        [Rpc("ping")]
        static object Ping(Args a) => new Dictionary<string, object> { ["pong"] = true, ["version"] = McpRuntime.Version };

        /// <summary>Reloads this mod's DLL from disk (used by build.ps1; the game's own file watcher is unreliable).</summary>
        [Rpc("reload_mod")]
        static object ReloadMod(Args a)
        {
            string path = Threads.Main(() =>
            {
                var info = Singleton<ColossalFramework.Plugins.PluginManager>.instance.FindPluginInfo(typeof(Rpc).Assembly);
                if (info == null) throw new McpError("Plugin info for this mod not found");
                var go = new GameObject("CitiesSkylinesMCP-Reloader");
                UnityEngine.Object.DontDestroyOnLoad(go);
                go.AddComponent<ModReloader>().ModPath = info.modPath;
                return info.modPath;
            });
            return new Dictionary<string, object> { ["reloading"] = path };
        }

        [Rpc("status")]
        static object Status(Args a)
        {
            return Threads.Main(() =>
            {
                var r = new Dictionary<string, object>();
                r["mod_version"] = McpRuntime.Version;
                r["mod_build"] = typeof(McpRuntime).Assembly.GetName().Name.Replace("CitiesSkylinesMCP_", "");
                r["game_version"] = BuildConfig.applicationVersion;
                bool loading = Singleton<LoadingManager>.exists && Singleton<LoadingManager>.instance.m_currentlyLoading;
                r["loading"] = loading;
                r["level_loaded"] = Util.LevelLoaded;
                r["mode"] = loading ? "Loading" : (Util.LevelLoaded ? McpRuntime.ModeName : "MainMenu");
                if (Util.LevelLoaded)
                {
                    var sm = Singleton<SimulationManager>.instance;
                    var md = sm.m_metaData;
                    if (md != null)
                    {
                        r["city_name"] = md.m_CityName;
                        r["map_name"] = md.m_MapName;
                        r["environment"] = md.m_environment;
                    }
                    r["game_date"] = sm.m_currentGameTime.ToString("yyyy-MM-dd HH:mm");
                    r["time_of_day"] = Util.R(sm.m_currentDayTimeHour, 2);
                    r["is_night"] = sm.m_isNightTime;
                    r["paused"] = sm.SimulationPaused;
                    r["speed"] = sm.SelectedSimulationSpeed;
                    if (McpRuntime.ModeName == "Game")
                    {
                        r["money"] = Singleton<EconomyManager>.instance.LastCashAmount / 100.0;
                        r["population"] = Singleton<DistrictManager>.instance.m_districts.m_buffer[0].m_populationData.m_finalCount;
                        var gam = Singleton<GameAreaManager>.instance;
                        r["tiles_unlocked"] = gam.m_areaCount;
                        r["tiles_max"] = gam.MaxAreaCount;
                        try
                        {
                            var ms = Singleton<UnlockManager>.instance.GetCurrentMilestone();
                            if ((object)ms != null) r["next_milestone"] = ms.GetLocalizedName();
                        }
                        catch { }
                    }
                    r["counts"] = new Dictionary<string, object>
                    {
                        ["buildings"] = Singleton<BuildingManager>.instance.m_buildingCount,
                        ["segments"] = Singleton<NetManager>.instance.m_segmentCount,
                        ["nodes"] = Singleton<NetManager>.instance.m_nodeCount,
                        ["vehicles"] = Singleton<VehicleManager>.instance.m_vehicleCount,
                        ["citizens"] = Singleton<CitizenManager>.instance.m_citizenCount,
                        ["trees"] = Singleton<TreeManager>.instance.m_treeCount,
                        ["props"] = Singleton<PropManager>.instance.m_propCount,
                        ["zone_blocks"] = Singleton<ZoneManager>.instance.m_blockCount,
                        ["districts"] = Singleton<DistrictManager>.instance.m_districtCount,
                        ["transport_lines"] = Singleton<TransportManager>.instance.m_lineCount,
                    };
                }
                var owned = new List<object>();
                foreach (SteamHelper.DLC dlc in Enum.GetValues(typeof(SteamHelper.DLC)))
                {
                    try { if ((int)dlc != 0 && SteamHelper.IsDLCOwned(dlc)) owned.Add(dlc.ToString()); } catch { }
                }
                r["owned_dlc"] = owned;
                r["mcp_port"] = McpRuntime.Port;
                return r;
            });
        }

        // ------------------------------------------------------------------ simulation

        [Rpc("simulation")]
        static object Simulation(Args a)
        {
            Util.RequireLevel();
            Threads.Main(() =>
            {
                var sm = Singleton<SimulationManager>.instance;
                if (a.Has("speed"))
                {
                    int s = a.Int("speed");
                    if (s < 1 || s > 3) throw new McpError("speed must be 1, 2 or 3");
                    sm.SelectedSimulationSpeed = s; // also unpauses (game behaviour)
                }
                if (a.Has("paused")) sm.SimulationPaused = a.Bool("paused");
                if (a.Has("day_night_cycle")) sm.m_enableDayNight = a.Bool("day_night_cycle");
            });
            if (a.Has("time_of_day"))
            {
                float hour = a.Float("time_of_day");
                if (hour < 0 || hour >= 24) throw new McpError("time_of_day must be in [0, 24)");
                Threads.Sim(() =>
                {
                    var sm = Singleton<SimulationManager>.instance;
                    uint target = (uint)Mathf.RoundToInt(hour * SimulationManager.DAYTIME_HOUR_TO_FRAME) & (SimulationManager.DAYTIME_FRAMES - 1);
                    sm.m_dayTimeOffsetFrames = (target - sm.m_currentFrameIndex) & (SimulationManager.DAYTIME_FRAMES - 1);
                    sm.m_dayTimeFrame = (sm.m_currentFrameIndex + sm.m_dayTimeOffsetFrames) & (SimulationManager.DAYTIME_FRAMES - 1);
                });
            }
            return Threads.Main(() =>
            {
                var sm = Singleton<SimulationManager>.instance;
                return (object)new Dictionary<string, object>
                {
                    ["paused"] = sm.SimulationPaused,
                    ["speed"] = sm.SelectedSimulationSpeed,
                    ["day_night_cycle"] = sm.m_enableDayNight,
                    ["time_of_day"] = Util.R(sm.m_currentDayTimeHour, 2),
                    ["game_date"] = sm.m_currentGameTime.ToString("yyyy-MM-dd HH:mm"),
                    ["frame"] = sm.m_currentFrameIndex,
                };
            });
        }

        // ------------------------------------------------------------------ economy

        static readonly string[] TaxTargets = { "residential", "residential_low", "residential_high", "commercial", "commercial_low", "commercial_high", "industrial", "office" };

        static void TaxClass(string target, out ItemClass.Service service, out ItemClass.SubService[] subs)
        {
            switch (target.ToLowerInvariant())
            {
                case "residential": service = ItemClass.Service.Residential; subs = new[] { ItemClass.SubService.None }; return;
                case "residential_low": service = ItemClass.Service.Residential; subs = new[] { ItemClass.SubService.ResidentialLow, ItemClass.SubService.ResidentialLowEco }; return;
                case "residential_high": service = ItemClass.Service.Residential; subs = new[] { ItemClass.SubService.ResidentialHigh, ItemClass.SubService.ResidentialHighEco, ItemClass.SubService.ResidentialWallToWall }; return;
                case "commercial": service = ItemClass.Service.Commercial; subs = new[] { ItemClass.SubService.None }; return;
                case "commercial_low": service = ItemClass.Service.Commercial; subs = new[] { ItemClass.SubService.CommercialLow }; return;
                case "commercial_high": service = ItemClass.Service.Commercial; subs = new[] { ItemClass.SubService.CommercialHigh, ItemClass.SubService.CommercialWallToWall }; return;
                case "industrial": service = ItemClass.Service.Industrial; subs = new[] { ItemClass.SubService.None }; return;
                case "office": service = ItemClass.Service.Office; subs = new[] { ItemClass.SubService.OfficeGeneric, ItemClass.SubService.OfficeWallToWall, ItemClass.SubService.OfficeFinancial }; return;
                default: throw new McpError("Unknown tax target '" + target + "'. Use one of: " + string.Join(", ", TaxTargets));
            }
        }

        static readonly ItemClass.Service[] BudgetServices =
        {
            ItemClass.Service.Electricity, ItemClass.Service.Water, ItemClass.Service.Garbage, ItemClass.Service.HealthCare,
            ItemClass.Service.FireDepartment, ItemClass.Service.PoliceDepartment, ItemClass.Service.Education,
            ItemClass.Service.Beautification, ItemClass.Service.Monument, ItemClass.Service.PublicTransport, ItemClass.Service.Road,
            ItemClass.Service.Disaster, ItemClass.Service.Museums, ItemClass.Service.VarsitySports, ItemClass.Service.Fishing,
            ItemClass.Service.ServicePoint, ItemClass.Service.Hotel
        };

        static readonly ItemClass.SubService[] TransportSubs =
        {
            ItemClass.SubService.PublicTransportBus, ItemClass.SubService.PublicTransportMetro, ItemClass.SubService.PublicTransportTrain,
            ItemClass.SubService.PublicTransportShip, ItemClass.SubService.PublicTransportPlane, ItemClass.SubService.PublicTransportTaxi,
            ItemClass.SubService.PublicTransportTram, ItemClass.SubService.PublicTransportMonorail, ItemClass.SubService.PublicTransportCableCar,
            ItemClass.SubService.PublicTransportTrolleybus, ItemClass.SubService.PublicTransportPost, ItemClass.SubService.PublicTransportTours
        };

        static void SetCash(long cents)
        {
            var em = Singleton<EconomyManager>.instance;
            var t = typeof(EconomyManager);
            var f1 = t.GetField("m_cashAmount", BindingFlags.Instance | BindingFlags.NonPublic);
            var f2 = t.GetField("m_lastCashAmount", BindingFlags.Instance | BindingFlags.NonPublic);
            if (f1 == null || f2 == null) throw new McpError("EconomyManager cash fields not found (game version changed?)");
            f1.SetValue(em, cents);
            f2.SetValue(em, cents);
        }

        static object EconomySnapshot()
        {
            var em = Singleton<EconomyManager>.instance;
            var r = new Dictionary<string, object>();
            r["money"] = em.LastCashAmount / 100.0;
            r["internal_money"] = em.InternalCashAmount / 100.0;
            r["last_cash_delta"] = em.LastCashDelta / 100.0;
            var taxes = new Dictionary<string, object>();
            foreach (var t in TaxTargets)
            {
                TaxClass(t, out var svc, out var subs);
                taxes[t] = em.GetTaxRate(svc, subs[0], ItemClass.Level.Level1);
            }
            r["tax_rates"] = taxes;
            var budgets = new Dictionary<string, object>();
            foreach (var s in BudgetServices)
            {
                if (s == ItemClass.Service.PublicTransport)
                {
                    foreach (var sub in TransportSubs)
                        budgets[sub.ToString()] = new Dictionary<string, object> { ["day"] = em.GetBudget(s, sub, false), ["night"] = em.GetBudget(s, sub, true) };
                }
                else
                {
                    budgets[s.ToString()] = new Dictionary<string, object> { ["day"] = em.GetBudget(s, ItemClass.SubService.None, false), ["night"] = em.GetBudget(s, ItemClass.SubService.None, true) };
                }
            }
            r["budgets"] = budgets;
            em.GetIncomeAndExpenses(ItemClass.Service.None, ItemClass.SubService.None, ItemClass.Level.None, out long inc, out long exp);
            r["weekly_income_total"] = inc / 100.0;
            r["weekly_expenses_total"] = exp / 100.0;
            r["loan_expenses"] = em.GetLoanExpenses() / 100.0;
            r["policy_expenses"] = em.GetPolicyExpenses() / 100.0;
            var loans = new List<object>();
            for (int i = 0; i < EconomyManager.MAX_LOANS; i++)
            {
                if (em.GetLoan(i, out var loan) && loan.m_amountTaken > 0)
                    loans.Add(new Dictionary<string, object> { ["index"] = i, ["bank"] = em.GetBankName(i), ["taken"] = loan.m_amountTaken / 100.0, ["left"] = loan.m_amountLeft / 100.0, ["interest_rate"] = loan.m_interestRate / 100.0, ["length_weeks"] = loan.m_length });
            }
            r["loans"] = loans;
            return r;
        }

        [Rpc("economy")]
        static object Economy(Args a)
        {
            Util.RequireGame();
            string action = (a.Str("action", "get") ?? "get").ToLowerInvariant();
            switch (action)
            {
                case "get":
                    break;
                case "set_money":
                {
                    long cents = (long)Math.Round(a.ReqDouble("amount") * 100.0);
                    Threads.Sim(() => SetCash(cents));
                    break;
                }
                case "add_money":
                {
                    long cents = (long)Math.Round(a.ReqDouble("amount") * 100.0);
                    Threads.Sim(() =>
                    {
                        var em = Singleton<EconomyManager>.instance;
                        if (cents < 0)
                        {
                            SetCash(em.InternalCashAmount + cents);
                            return;
                        }
                        long left = cents;
                        while (left > 0)
                        {
                            int chunk = (int)Math.Min(left, int.MaxValue / 2);
                            em.AddResource(EconomyManager.Resource.RewardAmount, chunk, ItemClass.Service.None, ItemClass.SubService.None, ItemClass.Level.None);
                            left -= chunk;
                        }
                    });
                    break;
                }
                case "set_tax":
                {
                    string target = a.ReqStr("target");
                    int rate = a.ReqInt("rate");
                    if (rate < 1 || rate > 29) throw new McpError("Tax rate must be between 1 and 29");
                    TaxClass(target, out var svc, out var subs);
                    Threads.Sim(() =>
                    {
                        foreach (var sub in subs)
                            Singleton<EconomyManager>.instance.SetTaxRate(svc, sub, ItemClass.Level.None, rate);
                    });
                    break;
                }
                case "set_budget":
                {
                    var svc = Util.ParseEnum<ItemClass.Service>(a.ReqStr("service"));
                    var sub = a.Has("sub_service") ? Util.ParseEnum<ItemClass.SubService>(a.Str("sub_service")) : ItemClass.SubService.None;
                    int budget = a.ReqInt("budget");
                    if (budget < 50 || budget > 150) throw new McpError("Budget must be between 50 and 150 (%)");
                    string when = (a.Str("time", "both") ?? "both").ToLowerInvariant();
                    Threads.Sim(() =>
                    {
                        var em = Singleton<EconomyManager>.instance;
                        if (when == "both" || when == "day") em.SetBudget(svc, sub, budget, false);
                        if (when == "both" || when == "night") em.SetBudget(svc, sub, budget, true);
                    });
                    break;
                }
                case "take_loan":
                {
                    int bank = a.Int("bank", 0);
                    Threads.Sim(() =>
                    {
                        var em = Singleton<EconomyManager>.instance;
                        if (em.GetLoan(bank, out _)) throw new McpError("Bank " + bank + " already has an active loan (pay_loan first)");
                        if (!em.GetLoanInfo(bank, out var offers) || offers == null || offers.Length == 0) throw new McpError("No loan offers for bank index " + bank);
                        var offer = offers[Mathf.Clamp(a.Int("offer", 0), 0, offers.Length - 1)];
                        // same scaling as the economy panel (offers are in currency units, loans in cents)
                        Threads.Drain(em.TakeNewLoan(bank, offer.m_amount * 100, offer.m_interest * 100, offer.m_length));
                    });
                    break;
                }
                case "pay_loan":
                {
                    int bank = a.ReqInt("bank");
                    Threads.Sim(() => Threads.Drain(Singleton<EconomyManager>.instance.PayLoanNow(bank)));
                    break;
                }
                default:
                    throw new McpError("Unknown economy action '" + action + "' (get, set_money, add_money, set_tax, set_budget, take_loan, pay_loan)");
            }
            // money values update on the next simulation tick; read on the simulation thread for consistency
            return Threads.Sim(() => EconomySnapshot());
        }

        // ------------------------------------------------------------------ statistics

        [Rpc("city_stats")]
        static object CityStats(Args a)
        {
            Util.RequireLevel();
            bool includeProblems = a.Bool("include_problems", true);
            return Threads.Main(() =>
            {
                var dm = Singleton<DistrictManager>.instance;
                ref District d = ref dm.m_districts.m_buffer[0];
                var zm = Singleton<ZoneManager>.instance;
                var r = new Dictionary<string, object>();
                r["population"] = d.m_populationData.m_finalCount;
                r["households"] = new Dictionary<string, object> { ["homes"] = d.m_residentialData.m_finalHomeOrWorkCount, ["occupied"] = d.m_residentialData.m_finalAliveCount, ["empty"] = d.m_residentialData.m_finalEmptyCount };
                r["jobs"] = new Dictionary<string, object> { ["workplaces"] = d.GetWorkplaceCount(), ["workers"] = d.GetWorkerCount(), ["unemployment_percent"] = d.GetUnemployment() };
                r["happiness"] = d.m_finalHappiness;
                r["crime_rate"] = d.m_finalCrimeRate;
                r["land_value"] = d.GetLandValue();
                r["ground_pollution"] = d.GetGroundPollution();
                r["demand"] = new Dictionary<string, object>
                {
                    ["residential"] = zm.m_actualResidentialDemand,
                    ["commercial"] = zm.m_actualCommercialDemand,
                    ["workplace"] = zm.m_actualWorkplaceDemand,
                };
                r["utilities"] = new Dictionary<string, object>
                {
                    ["electricity"] = Pair(d.GetElectricityCapacity(), d.GetElectricityConsumption()),
                    ["water"] = Pair(d.GetWaterCapacity(), d.GetWaterConsumption()),
                    ["sewage"] = Pair(d.GetSewageCapacity(), d.GetSewageAccumulation()),
                    ["heating"] = Pair(d.GetHeatingCapacity(), d.GetHeatingConsumption()),
                    ["garbage"] = new Dictionary<string, object> { ["landfill_amount"] = d.GetGarbageAmount(), ["landfill_capacity"] = d.GetGarbageCapacity(), ["incineration_capacity"] = d.GetIncinerationCapacity(), ["accumulation"] = d.GetGarbageAccumulation(), ["piles"] = d.GetGarbagePiles() },
                    ["water_pollution"] = d.GetWaterPollution(),
                };
                r["services"] = new Dictionary<string, object>
                {
                    ["healthcare_capacity"] = d.GetHealCapacity(),
                    ["sick"] = d.GetSickCount(),
                    ["deathcare"] = new Dictionary<string, object> { ["dead"] = d.GetDeadCount(), ["cemetery_amount"] = d.GetDeadAmount(), ["cemetery_capacity"] = d.GetDeadCapacity(), ["crematorium_capacity"] = d.GetCremateCapacity() },
                    ["police"] = new Dictionary<string, object> { ["criminals"] = d.GetCriminalAmount(), ["jail_capacity"] = d.GetCriminalCapacity() },
                    ["education"] = new Dictionary<string, object>
                    {
                        ["elementary"] = new Dictionary<string, object> { ["capacity"] = d.GetEducation1Capacity(), ["need"] = d.GetEducation1Need(), ["rate"] = d.GetEducation1Rate() },
                        ["high_school"] = new Dictionary<string, object> { ["capacity"] = d.GetEducation2Capacity(), ["need"] = d.GetEducation2Need(), ["rate"] = d.GetEducation2Rate() },
                        ["university"] = new Dictionary<string, object> { ["capacity"] = d.GetEducation3Capacity(), ["need"] = d.GetEducation3Need(), ["rate"] = d.GetEducation3Rate() },
                    },
                };
                r["zoned_buildings"] = new Dictionary<string, object>
                {
                    ["residential"] = PrivateStats(d.m_residentialData),
                    ["commercial"] = PrivateStats(d.m_commercialData),
                    ["industrial"] = PrivateStats(d.m_industrialData),
                    ["office"] = PrivateStats(d.m_officeData),
                };
                r["import_export"] = new Dictionary<string, object> { ["import"] = d.GetImportAmount(), ["export"] = d.GetExportAmount() };
                r["tourist_visits"] = d.m_tourist1Data.m_averageVisits + d.m_tourist2Data.m_averageVisits + d.m_tourist3Data.m_averageVisits;
                try
                {
                    var vm = Singleton<VehicleManager>.instance;
                    r["traffic_flow_percent"] = vm.m_lastTrafficFlow;
                }
                catch { }
                if (includeProblems) r["problems"] = QueryTools.ProblemSummary(10);
                return (object)r;
            });
        }

        static Dictionary<string, object> Pair(int capacity, int consumption) =>
            new Dictionary<string, object> { ["capacity"] = capacity, ["consumption"] = consumption, ["surplus"] = capacity - consumption };

        static Dictionary<string, object> PrivateStats(DistrictPrivateData p) => new Dictionary<string, object>
        {
            ["buildings"] = p.m_finalBuildingCount,
            ["abandoned"] = p.m_finalAbandonedCount,
            ["burned"] = p.m_finalBurnedCount,
            ["collapsed"] = p.m_finalCollapsedCount,
            ["happiness"] = p.m_finalHappiness,
            ["average_level"] = p.m_finalLevel,
            ["units"] = p.m_finalHomeOrWorkCount,
            ["occupied_units"] = p.m_finalAliveCount,
        };
    }
}
