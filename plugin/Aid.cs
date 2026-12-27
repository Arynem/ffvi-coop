using System.Collections.Generic;
using System.Linq;
using HarmonyLib;
using Last.Battle;
using Last.Data.Master;
using Last.Management;
using Last.Systems;
using UnityEngine;

namespace FfviCoop;

/// Help that reaches the other parties in a shared battle.
///
/// What is meant for a whole party reaches everyone's: Hastega, a Cura on all, White Wind, most helping espers.
/// Healing, reviving or curing one character also does so for whoever needs it most in each other party.
/// Good conditions for a single character stay with that character.
///
/// Only the spell or item and how much it heals is sent. The rest is in the game's own tables in every copy.
static class Aid {
    // The game's functions for spells and items. Each has up to three values.
    const int Heal = 1, AddCondition = 9, AddConditions = 10, RemoveCondition = 11, RemoveConditions = 12, WhiteWind = 32, Revive = 34;
    const int Mp = 3, PartOfMax = 5;   // values of Heal and of Revive
    const int Fallen = 5, Undead = 15; // conditions
    // Float, Blink, Regen, Haste, Shell, Protect, Reflect, Reraise and Vanish. Others, such as Berserk, are nobody else's wish.
    static readonly HashSet<int> Good = new() { 17, 19, 20, 21, 22, 23, 24, 31, 33 };

    public record struct Help(bool Item, int Id, bool Wide, int Hp, int Mp);

    [HarmonyPatch(typeof(BattleActLog), nameof(BattleActLog.AddLog))]
    static class Acted {
        static void Postfix(BattleActData battleActData, Il2CppSystem.Collections.Generic.Dictionary<BattleUnitData, ICalcResult> calcResult) {
            try { if (Of(battleActData, calcResult) is { } help) Bosses.Offer(help); }
            catch (System.Exception e) { Plugin.Out.LogError("could not share a spell: " + e); }
        }
    }

    static Help? Of(BattleActData act, Il2CppSystem.Collections.Generic.Dictionary<BattleUnitData, ICalcResult> results) {
        if (act?.AttackUnitData?.TryCast<BattlePlayerData>() == null || act.TargetUnitDatas == null) return null;
        var on = act.TargetUnitDatas.Where(u => u != null).ToList();
        if (on.Count == 0 || on.Any(u => u.TryCast<BattlePlayerData>() == null)) return null;
        bool item = act.CurrentUseType == BattleActData.UseType.Item;
        int id = item ? (act.itemList is { Count: > 0 } i ? i[0].ContentId : 0) : act.abilityList is { Count: > 0 } a ? a[0].Id : 0;
        bool wide = on.Count > 1 || act.CurrentTargetType is BattleActData.TargetType.AllMember or BattleActData.TargetType.All;
        var functions = Functions(item, id);
        if (!functions.Any(f => f.Id is Heal or WhiteWind or RemoveCondition or RemoveConditions or Revive || wide && Adds(f).Any())) return null;
        int hp = 0, mp = 0, n = 0;
        if (results != null) foreach (var kv in results) {
            var r = kv.Value;
            if (r == null) continue;
            if (r.GetHitType() == Last.Systems.HitType.Recovery) { hp += r.GetValue(true); n++; }
            if (r.GetHitType() == Last.Systems.HitType.MPRecovery) { mp += r.GetValue(true); n++; }
            if (r.GetSubHitType() == Last.Systems.HitType.MPRecovery) mp += r.GetSubValue(true);
        }
        return new Help(item, id, wide, n > 0 ? hp / n : 0, n > 0 ? mp / n : 0);
    }

    static List<(int Id, int A, int B, int C)> Functions(bool item, int id) {
        var all = MasterManager.Instance;
        int group = 0;
        if (!item) group = all.GetData<Ability>(id)?.BattleFunctionGroupId ?? 0;
        else if (all.GetData<Content>(id) is { } c) group = all.GetData<Item>(c.TypeValue)?.BattleFunctionGroupId ?? 0;
        var g = group > 0 ? all.GetData<FunctionGroup>(group) : null;
        var list = new List<(int, int, int, int)>();
        if (g == null) return list;
        list.Add((g.Function1Id, g.Function1Value1, g.Function1Value2, g.Function1Value3));
        list.Add((g.Function2Id, g.Function2Value1, g.Function2Value2, g.Function2Value3));
        list.Add((g.Function3Id, g.Function3Value1, g.Function3Value2, g.Function3Value3));
        list.RemoveAll(f => f.Item1 == 0);
        return list;
    }

    static IEnumerable<int> Group(int id) {
        foreach (var kv in MasterManager.Instance.GetList<ConditionGroup>()) if (kv.Value.GroupId == id) yield return kv.Value.ConditionId;
    }
    static IEnumerable<int> Adds((int Id, int A, int B, int C) f) => (f.Id == AddCondition ? new[] { f.A } : f.Id == AddConditions ? Group(f.A) : new int[0]).Where(Good.Contains);
    static IEnumerable<int> Removes((int Id, int A, int B, int C) f) => f.Id == RemoveCondition ? new[] { f.A } : f.Id == RemoveConditions ? Group(f.A) : new int[0];

    static bool Has(BattleUnitData u, int condition) {
        foreach (var c in u.BattleUnitDataInfo.Parameter.CurrentConditionList) if (c.Id == condition) return true;
        return false;
    }

    /// Applies help from another party. Returns who it reached, or null if it did nothing.
    public static string Receive(Help help, List<BattlePlayerData> ours, System.Action<BattleUnitData, int> show) {
        var functions = Functions(help.Item, help.Id);
        var adds = functions.SelectMany(Adds).Distinct().ToList();
        var removes = functions.SelectMany(Removes).Distinct().ToList();
        var revive = functions.FirstOrDefault(f => f.Id == Revive);
        bool heals = functions.Any(f => f.Id is Heal or WhiteWind);
        var conditions = BattlePlugManager.Instance().BattleConditionController;
        var reached = new HashSet<string>();
        // Whoever has left the battle, or was swallowed or the like, is out of reach.
        var up = ours.Where(u => !BattleUtility.IsNotFight(u) && u.BattleUnitDataInfo.Parameter.CurrentHP > 0).ToList();
        void Reach(BattlePlayerData u) => reached.Add(u.GetOwnedCharacterData()?.Name ?? "your party");

        if (removes.Contains(Fallen)) {
            foreach (var u in ours.Where(u => Has(u, Fallen)).Take(help.Wide ? 4 : 1)) {
                var p = u.BattleUnitDataInfo.Parameter;
                int hp = Mathf.Clamp(revive.B == PartOfMax ? p.ConfirmedMaxHp() / Mathf.Max(1, revive.C) : p.ConfirmedMaxHp() * revive.C / 100, 1, p.ConfirmedMaxHp());
                conditions.InterruptRemoveCondition(u, Fallen);
                p.CurrentHP = hp;
                show(u, hp);
                Reach(u);
            }
            return Say(reached, ours);
        }
        var healed = up.Where(u => !Has(u, Undead));
        if (heals && help.Hp > 0) {
            float Left(BattlePlayerData u) => (float)u.BattleUnitDataInfo.Parameter.CurrentHP / u.BattleUnitDataInfo.Parameter.ConfirmedMaxHp();
            foreach (var u in healed.Where(u => Left(u) < 1).OrderBy(Left).Take(help.Wide ? 4 : 1).ToList()) {
                var p = u.BattleUnitDataInfo.Parameter;
                p.CurrentHP = Mathf.Min(p.CurrentHP + help.Hp, p.ConfirmedMaxHp());
                show(u, help.Hp);
                Reach(u);
            }
        }
        if (heals && help.Mp > 0) {
            float Left(BattlePlayerData u) => (float)u.BattleUnitDataInfo.Parameter.CurrentMP / Mathf.Max(1, u.BattleUnitDataInfo.Parameter.ConfirmedMaxMp());
            foreach (var u in healed.Where(u => Left(u) < 1).OrderBy(Left).Take(help.Wide ? 4 : 1).ToList()) {
                var p = u.BattleUnitDataInfo.Parameter;
                p.CurrentMP = Mathf.Min(p.CurrentMP + help.Mp, p.ConfirmedMaxMp());
                Reach(u);
            }
        }
        if (removes.Count > 0) foreach (var u in up.Where(u => removes.Any(c => Has(u, c))).Take(help.Wide ? 4 : 1).ToList()) {
            foreach (int c in removes) if (Has(u, c)) conditions.InterruptRemoveCondition(u, c);
            Reach(u);
        }
        if (help.Wide) foreach (int c in adds) foreach (var u in up.Where(u => !Has(u, c))) {
            if (!BattleUtility.IsAddable(u.BattleUnitDataInfo.Parameter.CurrentConditionList, MasterManager.Instance.GetData<Condition>(c))) continue;
            conditions.InterruptAddCondition(u, c);
            Reach(u);
        }
        return Say(reached, ours);
    }

    static string Say(HashSet<string> reached, List<BattlePlayerData> ours) => reached.Count == 0 ? null : reached.Count == 1 ? reached.First() : "your party";

    public static string NameOf(Help h) {
        var name = h.Item ? MessageManager.Instance.GetMessage(MasterManager.Instance.GetData<Content>(h.Id)?.MesIdName ?? "") : ContentUtitlity.GetAbilityName(h.Id);
        return System.Text.RegularExpressions.Regex.Replace(name ?? "", "<[^>]*>", "").Trim();
    }
}
