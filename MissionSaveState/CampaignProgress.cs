using System;
using System.Collections.Generic;
using BepInEx.Logging;
using HarmonyLib;
using Newtonsoft.Json;
using NuclearOption.Networking;
using UnityEngine;

namespace MissionSaveState;

internal sealed class CampaignProgress
{
    public float? ElapsedSeconds { get; set; }
    public float? Escalation { get; set; }
    public Dictionary<string, FactionProgress> Factions { get; set; }
    public PlayerProgress Player { get; set; }
    public List<FactoryProgress> Factories { get; set; }
    public Dictionary<string, UnitAmmo> Ammo { get; set; }

    [JsonIgnore] internal float? SceneTimeOffset;
    [JsonIgnore] internal float? AmmoWarningAt;
    [JsonIgnore] internal bool StartupFinished;
    [JsonIgnore] internal bool LedgerApplied;
    [JsonIgnore] internal bool MissingPlayerFactionWarned;
    [JsonIgnore] internal Player StartedPlayer;

    internal static CampaignProgress Capture(Dictionary<string, Unit> units, ManualLogSource log)
    {
        var state = new CampaignProgress
        {
            Factions = new Dictionary<string, FactionProgress>(StringComparer.Ordinal),
            Factories = new List<FactoryProgress>(),
            Ammo = new Dictionary<string, UnitAmmo>(StringComparer.Ordinal)
        };
        Try(log, "capture mission clock", () => state.ElapsedSeconds = NetworkSceneSingleton<MissionManager>.i.MissionTime);
        Try(log, "capture escalation", () => state.Escalation = NetworkSceneSingleton<MissionManager>.i.currentEscalation);
        Try(log, "capture factions", () =>
        {
            foreach (var hq in FactionRegistry.GetAllHQs())
            {
                Try(log, "capture a faction war record", () =>
                {
                    string name = hq.faction.factionName;
                    state.Factions[name] = FactionProgress.Capture(hq, log);
                });
            }
        });
        Try(log, "capture local player", () =>
        {
            if (GameManager.GetLocalPlayer<Player>(out var player))
                state.Player = PlayerProgress.Capture(player, log);
        });
        Try(log, "capture factory schedule", () => FactoryProgress.Capture(state.Factories, log));
        foreach (var entry in units)
        {
            Try(log, $"capture ammo for '{entry.Key}'", () =>
            {
                var ammo = UnitAmmo.Capture(entry.Key, entry.Value, log);
                if (ammo.HasData)
                    state.Ammo.Add(entry.Key, ammo);
            });
        }
        return state;
    }

    internal static void Try(ManualLogSource log, string operation, Action action)
    {
        try { action(); }
        catch (Exception ex) { log.LogWarning($"Sidecar could not {operation}: {ex.Message}"); }
    }

    internal static bool IsFinite(float value) => !float.IsNaN(value) && !float.IsInfinity(value);

    internal static bool ApplyFloat(ManualLogSource log, string name, float? value, Action<float> apply)
    {
        if (!value.HasValue)
            return false;
        bool applied = false;
        Try(log, $"restore {name}", () =>
        {
            if (!IsFinite(value.Value))
                throw new InvalidOperationException("Value must be finite.");
            apply(value.Value);
            applied = true;
        });
        return applied;
    }
}

internal sealed class FactionProgress
{
    public float? Score { get; set; }
    public float? BonusIncome { get; set; }
    public float? ExcessFundsThreshold { get; set; }
    public float? RegularIncome { get; set; }
    public float? JoinAllowance { get; set; }
    public float? TaxRate { get; set; }
    public float? KillReward { get; set; }
    public float? ExcessFundsDistributePercent { get; set; }
    public bool? PreventJoin { get; set; }
    public bool? PreventDonation { get; set; }
    public List<string> RestrictedAircraft { get; set; }
    public List<string> RestrictedWeapons { get; set; }
    public int? AiAircraftLimit { get; set; }
    public int? ExtraReservesPerPlayer { get; set; }
    public float? ReduceAiPerFriendlyPlayer { get; set; }
    public float? AddAiPerEnemyPlayer { get; set; }

    internal static FactionProgress Capture(FactionHQ hq, ManualLogSource log)
    {
        var state = new FactionProgress
        {
            Score = hq.factionScore,
            ExcessFundsThreshold = hq.excessFundsThreshold,
            RegularIncome = hq.regularIncome,
            JoinAllowance = hq.playerJoinAllowance,
            TaxRate = hq.playerTaxRate,
            KillReward = hq.killReward,
            ExcessFundsDistributePercent = hq.excessFundsDistributePercent,
            PreventJoin = hq.preventJoin,
            PreventDonation = hq.preventDonation,
            AiAircraftLimit = hq.AIAircraftLimit,
            ExtraReservesPerPlayer = hq.extraReservesPerPlayer,
            ReduceAiPerFriendlyPlayer = hq.reduceAIPerFriendlyPlayer,
            AddAiPerEnemyPlayer = hq.addAIPerEnemyPlayer,
            RestrictedAircraft = hq.restrictedAircraft == null ? null : new List<string>(hq.restrictedAircraft),
            RestrictedWeapons = hq.restrictedWeapons == null ? null : new List<string>(hq.restrictedWeapons)
        };
        CampaignProgress.Try(log, $"capture bonus income for '{hq.faction.factionName}'", () =>
            state.BonusIncome = (float)AccessTools.Field(typeof(FactionHQ), "bonusIncome").GetValue(hq));
        return state;
    }

    internal void Apply(string name, FactionHQ hq, ManualLogSource log)
    {
        CampaignProgress.ApplyFloat(log, $"{name} score", Score, value => hq.NetworkfactionScore = value);
        CampaignProgress.ApplyFloat(log, $"{name} bonus income", BonusIncome, value =>
            AccessTools.Field(typeof(FactionHQ), "bonusIncome").SetValue(hq, value));
        CampaignProgress.ApplyFloat(log, $"{name} excess funds threshold", ExcessFundsThreshold, value => hq.excessFundsThreshold = value);
        CampaignProgress.ApplyFloat(log, $"{name} regular income", RegularIncome, value => hq.regularIncome = value);
        CampaignProgress.ApplyFloat(log, $"{name} join allowance", JoinAllowance, value => hq.playerJoinAllowance = value);
        CampaignProgress.ApplyFloat(log, $"{name} tax rate", TaxRate, value => hq.playerTaxRate = value);
        CampaignProgress.ApplyFloat(log, $"{name} kill reward", KillReward, value => hq.killReward = value);
        CampaignProgress.ApplyFloat(log, $"{name} excess funds distribution", ExcessFundsDistributePercent,
            value => hq.excessFundsDistributePercent = value);
        CampaignProgress.ApplyFloat(log, $"{name} deployment reduction", ReduceAiPerFriendlyPlayer,
            value => hq.reduceAIPerFriendlyPlayer = value);
        CampaignProgress.ApplyFloat(log, $"{name} deployment increase", AddAiPerEnemyPlayer,
            value => hq.addAIPerEnemyPlayer = value);
        if (AiAircraftLimit.HasValue)
            CampaignProgress.Try(log, $"restore {name} aircraft deployment limit", () => hq.AIAircraftLimit = AiAircraftLimit.Value);
        if (ExtraReservesPerPlayer.HasValue)
            CampaignProgress.Try(log, $"restore {name} extra reserves", () => hq.extraReservesPerPlayer = ExtraReservesPerPlayer.Value);
        if (PreventJoin.HasValue)
            CampaignProgress.Try(log, $"restore {name} join restriction", () => hq.NetworkpreventJoin = PreventJoin.Value);
        if (PreventDonation.HasValue)
            CampaignProgress.Try(log, $"restore {name} donation restriction", () => hq.NetworkpreventDonation = PreventDonation.Value);
        if (RestrictedAircraft != null)
            CampaignProgress.Try(log, $"restore {name} aircraft restrictions", () => hq.NetworkrestrictedAircraft = RestrictedAircraft);
        if (RestrictedWeapons != null)
            CampaignProgress.Try(log, $"restore {name} weapon restrictions", () => hq.NetworkrestrictedWeapons = RestrictedWeapons);
    }
}

internal sealed class PlayerProgress
{
    public string Faction { get; set; }
    public int? Rank { get; set; }
    public float? Score { get; set; }
    public float? ScoreOffset { get; set; }
    public float? Allocation { get; set; }

    internal static PlayerProgress Capture(Player player, ManualLogSource log)
    {
        var state = new PlayerProgress
        {
            Faction = player.HQ?.faction.factionName,
            Rank = player.PlayerRank,
            Score = player.PlayerScore,
            Allocation = player.Allocation
        };
        CampaignProgress.Try(log, "capture player score offset", () =>
            state.ScoreOffset = (float)AccessTools.Field(typeof(Player), "scoreOffset").GetValue(player));
        return state;
    }

    internal bool Apply(Player player, ManualLogSource log)
    {
        bool applied = CampaignProgress.ApplyFloat(log, "player score", Score, value =>
            AccessTools.PropertySetter(typeof(Player), nameof(Player.PlayerScore)).Invoke(player, new object[] { value }));
        if (Rank.HasValue)
            CampaignProgress.Try(log, "restore player rank", () =>
            {
                player.SetRank(Rank.Value, setScoreOffset: false);
                applied = true;
            });
        applied |= CampaignProgress.ApplyFloat(log, "player score offset", ScoreOffset, value =>
            AccessTools.Field(typeof(Player), "scoreOffset").SetValue(player, value));
        applied |= CampaignProgress.ApplyFloat(log, "player allocation", Allocation, player.SetAllocation);
        return applied;
    }
}
