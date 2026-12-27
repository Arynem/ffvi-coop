#if DEBUG_HOOKS
using System;
using System.IO;
using System.Linq;
using Last.Management;
using UnityEngine;

namespace FfviCoop;

/// Test builds only: runs commands from $FFVI_COOP_DEBUG/cmd and appends results to $FFVI_COOP_DEBUG/out.
class DebugHooks {
    readonly Coop coop;
    readonly string dir = Environment.GetEnvironmentVariable("FFVI_COOP_DEBUG")?.Replace("{n}", Plugin.Cfg.Player.ToString());
    float next;
    public DebugHooks(Coop c) { coop = c; if (!string.IsNullOrEmpty(dir)) File.AppendAllText(dir + "/out", "ready\n"); }

    internal static bool Bare;
    [HarmonyLib.HarmonyPatch(typeof(Last.UI.KeyInput.TitleWindowController), nameof(Last.UI.KeyInput.TitleWindowController.PlayOpening))]
    static class DemoLog { static void Prefix() => Plugin.Out.LogInfo("TITLE DEMO"); }
    float watch; string seen;
    void Watch() {
        if (Time.unscaledTime > watch) return;
        var c = coop.Controller; var i = Last.Interpreter.Integrator.Instance;
        var s = $"map={Coop.Map} input={c?.InputEnable} active={c != null && c.fieldPlayer != null && c.fieldPlayer.gameObject.activeInHierarchy} stop={i?.isPlayerActStop} working={i?.working} story={Progress.Story} free={coop.Shared.Free}";
        if (s != seen) Plugin.Out.LogInfo($"WATCH {Time.unscaledTime:0.00} {s} pos={(coop.Me != null ? coop.Me.transform.localPosition.ToString() : "")}");
        seen = s;
    }

    bool stick; Last.Battle.BattleActData grabbed;
    public void Tick() {
        if (stick) { // recreate a fizzled attack that stays marked as under way after the last enemy fell
            var b = Last.Battle.BattlePlugManager.Instance(); var x = b?.BattleActExection;
            if (x != null && b.IsBattle()) {
                if (x.InStagingBattleActData?.AttackUnitData is { } who && who.TryCast<Last.Battle.BattleEnemyData>() == null) grabbed = x.InStagingBattleActData;
                else if (grabbed != null && x.InStagingBattleActData == null && b.GetEnemyUnits().All(u => u.BattleUnitDataInfo.Parameter.CurrentHP <= 0)) { x.inStagingBattleActData = grabbed; stick = false; grabbed = null; Plugin.Out.LogInfo("STICK"); }
            }
        }
        Watch();
        if (string.IsNullOrEmpty(dir) || Time.unscaledTime < next) return;
        next = Time.unscaledTime + 0.1f;
        if (!File.Exists(dir + "/cmd")) return;
        string text;
        try { text = File.ReadAllText(dir + "/cmd"); File.Delete(dir + "/cmd"); } catch (IOException) { return; }
        foreach (var line in text.Split('\n').Select(l => l.Trim()).Where(l => l != "")) {
            string r;
            try { r = Run(line.Split(' ')); } catch (Exception e) { r = "ERR " + e; }
            File.AppendAllText(dir + "/out", $"> {line}\n{r}\n.\n");
        }
    }

    [HarmonyLib.HarmonyPatch(typeof(Last.Map.EventProcedure), nameof(Last.Map.EventProcedure.Last_Map_IEventAccessor_EventEncountBoss))]
    static class BossLog { static void Prefix(Last.Data.Master.MonsterParty party, int battleBgAssetId) => Plugin.Out.LogInfo($"EVENT BOSS {party.Id} bg={battleBgAssetId}"); }
    [HarmonyLib.HarmonyPatch(typeof(Last.Map.EventProcedure), nameof(Last.Map.EventProcedure.EventEncount))]
    static class Encounters { static void Prefix(Last.Data.Master.MonsterParty party, int battleBgAssetId) => Plugin.Out.LogInfo($"EVENT FIGHT {party.Id} bg={battleBgAssetId}"); }

    static System.Collections.Generic.IEnumerable<Last.Data.User.OwnedItemData> Each(Il2CppSystem.Collections.Generic.Dictionary<int, Last.Data.User.OwnedItemData> d) {
        foreach (var kv in d) yield return kv.Value;
    }

    [System.Runtime.InteropServices.DllImport("user32")] static extern void keybd_event(byte key, byte scan, uint flags, nint extra);
    [System.Runtime.InteropServices.DllImport("user32")] static extern uint MapVirtualKeyW(uint code, uint kind);

    string Run(string[] a) {
        switch (a[0]) {
            case "chat": return coop.Chat.Test(a);
            case "cmds": return string.Join(" ", Resources.FindObjectsOfTypeAll(Il2CppInterop.Runtime.Il2CppType.Of<Last.UI.CommandMenuContentView>()).Select(o => o.Cast<Last.UI.CommandMenuContentView>()).Where(v => v.Data != null && v.gameObject.activeInHierarchy).Select(v => $"{v.Data.Id}={(v.IsEnable ? "on" : "off")}")) + $" open={Last.UI.MenuManager.instance?.IsOpen}";
            case "pic": ScreenCapture.CaptureScreenshot(a[1]); return "ok";
            case "over": { var o = Party.Find<Last.UI.KeyInput.GameOverPopupController>(); return o == null ? "none" : $"open={o.IsOpen} state={o.stateMachine?.Current}"; }
            case "typed": new System.Threading.Thread(() => { foreach (var k in a.Skip(1)) { byte v = byte.Parse(k.TrimStart('+')); bool shift = k[0] == '+'; if (shift) keybd_event(16, 42, 0, 0); keybd_event(v, (byte)MapVirtualKeyW(v, 0), 0, 0); System.Threading.Thread.Sleep(45); keybd_event(v, (byte)MapVirtualKeyW(v, 0), 2, 0); if (shift) keybd_event(16, 42, 2, 0); System.Threading.Thread.Sleep(30); } }).Start(); return "ok";
            case "slots": return string.Join("\n", SaveSlotManager.Instance().SaveSlotDataList.ToArray().Where(s => s != null && s.IsSuccess).Select(s => $"slot {s.Id} {s.CurrentArea} {s.CurrentLocation} {s.TimeStamp}"));
            case "load": {
                var m = SaveSlotManager.Instance();
                m.CurrentSlotId = int.Parse(a[1]);
                m.GotoLoadSaveData(m.GetTargetSaveSlotData(int.Parse(a[1])));
                return "loading";
            }
            case "state": {
                var me = coop.Me;
                var s = $"status={coop.Status} map={Coop.Map} focused={Application.isFocused} screen={Screen.width}x{Screen.height} me={(me == null ? "none" : me.transform.localPosition.ToString() + " active=" + me.gameObject.activeInHierarchy + " sprite=" + me.SpriteRenderer?.sprite?.name + " parent=" + me.transform.parent?.name)}";
                return string.Join("\n", new[] { s }.Concat(coop.Others.Describe()));
            }
            case "list": return UnityEngine.Object.FindObjectsOfType(Il2CppInterop.Runtime.Il2CppType.Of<Last.UI.KeyInput.LoadGameWindowController>()).Length > 0 ? "SaveList" : "other";
            case "screen": return UnityEngine.Object.FindObjectsOfType(Il2CppInterop.Runtime.Il2CppType.Of<Last.UI.KeyInput.SavePopup>()).Length > 0 ? "LoadPopup" : "other";
            case "bird": {
                var fc = coop.Controller.mapHandle.TryCast<Last.Map.FieldController>();
                var o = $"view={fc.MapViewType} bird={fc.IsBirdView} cells={coop.Controller.mapHandle.GetMapHorizontalCellLength()}x{coop.Controller.mapHandle.GetMapVerticalCellLength()}";
                var me = coop.Me.transform.localPosition;
                foreach (var x in UnityEngine.Object.FindObjectsOfType(Il2CppInterop.Runtime.Il2CppType.Of<Last.Entity.Field.FieldSpriteEntity>())) {
                    var e = x.Cast<Last.Entity.Field.FieldSpriteEntity>();
                    var d = e.transform.localPosition - me;
                    var r = e.SpriteRenderer;
                    if (d.x * d.x + d.y * d.y > 400 * 400 || r == null || r.sprite == null) continue;
                    o += $"\n{e.name} d={d.x},{d.y},{d.z} rend={r.transform.position.x:f2},{r.transform.position.y:f2},{r.transform.position.z:f2} rs={r.transform.lossyScale} rot={r.transform.eulerAngles} bounds={r.bounds.size} order={r.sortingOrder} mat={r.sharedMaterial?.shader?.name} piv={r.sprite.pivot} up={r.transform.parent?.name}/{r.transform.parent?.parent?.name}";
                }
                return o;
            }
            case "shared": return coop.Shared.Describe();
            case "free": { var f = coop.Controller; var i = Last.Interpreter.Integrator.Instance; return $"{f.GetIl2CppType().Name} input={f.InputEnable} active={f.gameObject.activeInHierarchy} player={f.fieldPlayer?.gameObject.activeInHierarchy} stop={i?.isPlayerActStop} working={i?.working} fieldScript={i?.isFieldScript} mapScript={i?.isMapScript} move={f.fieldPlayer?.moveState} all={string.Join(",", UnityEngine.Object.FindObjectsOfType(Il2CppInterop.Runtime.Il2CppType.Of<Last.Map.FieldPlayerController>()).Select(x => x.GetIl2CppType().Name + ":" + x.Cast<Last.Map.FieldPlayerController>().InputEnable))}"; }
            case "warp": { var h = coop.Controller.eventHandle; var d = new Last.Map.LoadData(); d.NextMapData(int.Parse(a[1]), a.Length > 2 ? int.Parse(a[2]) : 1, Last.Map.ViewType.Normal); h.EventGotoMap(d, true, false); return "ok"; }
            case "scene": { // enters a map with this scene, as the game's own scripts do
                var h = coop.Controller.eventHandle; var d = new Last.Map.LoadData(); d.NextMapData(int.Parse(a[1]), a.Length > 3 ? int.Parse(a[3]) : 1, Last.Map.ViewType.Normal);
                if (a.Length > 2) d.ScriptName = a[2];
                h.EventGotoMap(d, true, false); return "ok";
            }
            case "core": { var i = Last.Interpreter.Integrator.Instance; var c = i.mainCore; return $"script={i.scriptName} reserved={i.reservedScript} pc={c?.pc} working={i.working} paused={i.isPauseScript} map={i.ChangeMapReady} msg={i.MessageReady} end={i.endCondition} puppets={i.IsPuppetCoreAlive()} skip={i.isSkipInitialize}"; }
            case "consts": { var o = ""; foreach (var p in typeof(Serial.FF6.Management.SpcialFlagData).GetProperties(System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic)) if (p.PropertyType == typeof(int)) o += $"{p.Name}={p.GetValue(null)} "; return o + "switch=" + new Serial.FF6.Management.SpcialFlagData().CanPartySwitching(); }
            case "noship": foreach (var t in UserDataManager.Instance().OwnedTransportationList) if (t.Id == int.Parse(a[1])) { t.SetDataStorageFlag(false); t.MapId = -1; t.Position = new Vector3(1000, 1000, 0); } return "ok";
            case "getoff": Last.Interpreter.Instructions.SystemCall.Current.GetOffTransportationBackground(Last.Interpreter.Integrator.Instance.mainCore.Cast<Last.Interpreter.MainCore>()); return "ok";
            case "act": { // makes these scenes known on every map, then starts the first one the way touching somebody does
                var store = coop.Controller.mapHandle.TryCast<Last.Map.FieldController>().mapManager.residentScriptData; int n = 0;
                foreach (var name in a.Skip(1)) {
                    if (store.scriptList.ContainsKey(name)) continue;
                    var t = new TextAsset(TextAsset.CreateOptions.CreateNativeObject, File.ReadAllText(dir + "/../../scripts/" + name + ".json").Replace("\"TreasureBox\"", "\"Nop\"")); // no chest here
                    t.name = name; t.hideFlags = HideFlags.HideAndDontSave; UnityEngine.Object.DontDestroyOnLoad(t);
                    store.SetScript(name, t, "map_script", name, false); n++;
                }
                Last.Interpreter.Integrator.Instance.CancelReservedScript();
                var by = coop.Controller.eventHandle.Cast<Last.Map.EventProcedure>().CreateActionScript(); by.scriptName = a[1]; by.endChangeState = true;
                var g = Last.Interpreter.Integrator.Instance; g.SetScriptName(a[1]); by.ChangeStateOfStartScript();
                return $"{g.Execute(store.GetScript(a[1]).text.TrimStart((char)0xFEFF), by.Cast<Last.Interpreter.ICallbacks>(), true)} loaded {n}";
            }
            case "script": return "" + coop.Controller.eventHandle.Cast<Last.Map.EventProcedure>().EventRunScript(a[1], null);
            case "sflag": { var ds = Last.Interpreter.DataStorage.Instance; int i = (int.Parse(a[1]) - 1) * 256 + int.Parse(a[2]); return $"{(ds.scenario.bits[i / 32] >> (i % 32)) & 1} raw={i}"; }
            case "open": {
                var b = UnityEngine.Object.FindObjectsOfType(Il2CppInterop.Runtime.Il2CppType.Of<Last.Entity.Field.FieldTresureBox>()).Select(o => o.Cast<Last.Entity.Field.FieldTresureBox>()).First(x => x.tresureBoxProperty.FlagId == int.Parse(a[1]));
                b.TakeAction(coop.Me); return "ok";
            }
            case "title": return UnityEngine.Object.FindObjectsOfType(Il2CppInterop.Runtime.Il2CppType.Of<Last.UI.KeyInput.TitleWindowController>()).Select(o => o.Cast<Last.UI.KeyInput.TitleWindowController>()).Select(t => $"idle={t.IsIdleState()} state={t.stateMachine?.Current}").FirstOrDefault() ?? "none";
            case "json": { var m = Last.Map.SaveMapManager.Instance; m.DelegateSetupParameters?.Invoke(false); var j = m.ToJson(false); return $"user={UserDataManager.Instance().ToJSON(false).Length} map={j.Length} data={Last.Interpreter.DataStorage.Instance.Serialize().Length}\n{j}"; }
            case "go": {
                var t = UnityEngine.Object.FindObjectOfType(Il2CppInterop.Runtime.Il2CppType.Of<Last.UI.KeyInput.TitleWindowController>()).Cast<Last.UI.KeyInput.TitleWindowController>();
                var c = t.loadGameController;
                switch (a[1]) {
                    case "1": t.stateMachine.Change(Last.UI.KeyInput.TitleWindowController.State.LoadGame); break;
                    case "2": {
                        var l = c.listController; int at = -1;
                        for (int i = 0; i < l.contentList.Count; i++) if (l.contentList[i].SlotData?.Id == int.Parse(a[2])) at = i;
                        if (at < 0) return "slot not in list";
                        l.selectCursor.Index = at; l.SelectContent(l.selectCursor, default); if (a.Length > 3) l._UpdateController_b__43_0(); else { l.CurrentSlotData = l.contentList[at].SlotData; l.OnKeyAction.Invoke(); }
                    } break;
                    case "0": break;
                    case "3": c.savePopup.OnPositiveAction.Invoke(); break;
                }
                return $"cursor={c.listController?.selectCursor?.Index} data={c.listController?.CurrentSlotData?.Id} key={c.listController?.OnKeyAction != null} list={string.Join(",", Enumerable.Range(0, c.listController?.contentList?.Count ?? 0).Select(i => c.listController.contentList[i].SlotData?.Id.ToString() ?? "-"))} yes={c.savePopup?.OnPositiveAction != null} title={t.stateMachine.Current} load={c.stateMachine?.Current} popup={c.savePopup?.gameObject.activeInHierarchy} slot={SaveSlotManager.Instance().CurrentSlotId}";
            }
            case "partyinfo": return coop.Party?.Describe();
            case "setup": Last.Map.SaveMapManager.Instance.DelegateSetupParameters?.Invoke(false); return "ok";
            case "capture": { var w = System.Diagnostics.Stopwatch.StartNew(); var b = Party.Capture(); return $"{b.Length} bytes in {w.ElapsedMilliseconds} ms"; }
            case "rt": {
                var f = Last.Camera.FrontRenderTarget.Instance;
                var o = $"cur={f.currentType} prev={f.prevType} size={f.currentScreenSize} ";
                for (int i = 0; i < f.targets.Length; i++) o += $"[{i} {f.targets[i].tex?.name} {f.targets[i].tex?.width}x{f.targets[i].tex?.height} {f.targets[i].tex?.GetInstanceID()}]";
                foreach (var x in Resources.FindObjectsOfTypeAll(Il2CppInterop.Runtime.Il2CppType.Of<Camera>())) { var c = x.Cast<Camera>(); if (c.isActiveAndEnabled) o += $"\ncam {c.name} d={c.depth} rt={c.targetTexture?.GetInstanceID()} {c.targetTexture?.name}"; }
                var m = Party.Find<BirdViewMesh>(); o += $"\nmesh rt={m?.mapRenderTexture?.GetInstanceID()} mat={m?.materialClone?.mainTexture?.GetInstanceID()}";
                return o;
            }
            case "fix": {
                bool bird = coop.Controller.mapHandle.TryCast<Last.Map.FieldController>()?.IsBirdView == true;
                switch (a[1]) {
                    case "1": Party.Find<BirdViewMesh>()?.UpdateRenderTexture(); break;
                    case "2": Last.Camera.FrontRenderTarget.SetFieldTarget(bird, true); break;
                    case "3": Party.Find<Last.Camera.CommonCamera>().ResetRenderTargets(); break;
                }
                return "ok " + bird;
            }
            case "save": return $"{SaveSlotManager.Instance().Save(int.Parse(a[1]), null, false)}";
            case "gear": return string.Join(" ", UserDataManager.Instance().OwnedCharacterList.ToArray().Where(c => c.Id == int.Parse(a[1])).SelectMany(c => Enumerable.Range(1, 6).Select(i => { c.EquipmentData.TryGetValue((Last.Defaine.EquipSlotType)i, out var it); return $"{i}={it?.ContentId}"; })));
            case "unequip": { var c = UserDataManager.Instance().OwnedCharacterList.ToArray().First(x => x.Id == int.Parse(a[1])); c.EquipmentData.Remove((Last.Defaine.EquipSlotType)int.Parse(a[2])); return "ok"; }
            case "below": { // stand under the chest with this flag
                var b = UnityEngine.Object.FindObjectsOfType(Il2CppInterop.Runtime.Il2CppType.Of<Last.Entity.Field.FieldTresureBox>()).Select(o => o.Cast<Last.Entity.Field.FieldTresureBox>()).First(x => x.tresureBoxProperty.FlagId == int.Parse(a[1]));
                var m = Last.Map.SaveMapManager.Instance; m.DelegateSetupParameters?.Invoke(false);
                var p = System.Text.Json.JsonDocument.Parse(System.Text.Json.JsonDocument.Parse(m.ToJson(false)).RootElement.GetProperty("playerEntity").GetString()).RootElement.GetProperty("position");
                var d = b.transform.localPosition - coop.Me.transform.localPosition;
                var at = new Vector3((float)p.GetProperty("x").GetDouble() + d.x / 16, (float)p.GetProperty("y").GetDouble() - d.y / 16 + 1, d.z + (float)p.GetProperty("z").GetDouble());
                var l = new Last.Map.LoadData(); l.NextMapData(Coop.Map, at, 1, 0, Last.Map.ViewType.Normal);
                coop.Controller.eventHandle.EventGotoMap(l, true, false); return $"to {at}";
            }
            case "shift": { // move this many cells
                var m = Last.Map.SaveMapManager.Instance; m.DelegateSetupParameters?.Invoke(false);
                var p = System.Text.Json.JsonDocument.Parse(System.Text.Json.JsonDocument.Parse(m.ToJson(false)).RootElement.GetProperty("playerEntity").GetString()).RootElement.GetProperty("position");
                var d = new Vector3(int.Parse(a[1]) * 16, int.Parse(a[2]) * 16, 0);
                var at = new Vector3((float)p.GetProperty("x").GetDouble() + d.x / 16, (float)p.GetProperty("y").GetDouble() - d.y / 16, d.z + (float)p.GetProperty("z").GetDouble());
                var l = new Last.Map.LoadData(); l.NextMapData(Coop.Map, at, 1, 0, coop.Controller.mapHandle.TryCast<Last.Map.FieldController>().MapViewType);
                coop.Controller.eventHandle.EventGotoMap(l, true, false); return $"to {at}";
            }
            case "totitle": if (a.Length > 1) Party.Confirm(Party.Prompt()); else Party.Prompt().OpenBackToTitlePopup(); return "ok";
            case "sizes": { var d = Last.Interpreter.DataStorage.Instance; return $"scenario={d.scenario.bits.Length}w treasure={d.treasure.bits.Length}w global={d.global.Length}"; }
            case "items": { var u = UserDataManager.Instance(); return $"gil={u.OwendGil} espers={u.OwnedMagicStoneList.Count} " + string.Join(" ", Each(u.normalOwnedItems).Select(i => $"{i.ContentId}:{i.Count}/{i.EquipCount}")); }
            case "party": { var u = UserDataManager.Instance(); return string.Join(" ", u.OwnedCharacterList.ToArray().Select(c => $"{c.Id}:{c.Name}:{(c.IsEnableCorps ? "on" : "off")}")) + " | " + string.Join(" ", u.corpsList.ToArray().Select(c => $"{c.CharacterId}/{c.Id}")); }
            case "give": new OwnedItemClient().AddOwnedItem(int.Parse(a[1]), int.Parse(a[2])); return "ok";
            case "take": new OwnedItemClient().RemoveOwnedItem(int.Parse(a[1]), int.Parse(a[2])); return "ok";
            case "gil": new OwnedItemClient().AddGil(int.Parse(a[1])); return "ok";
            case "flag": Last.Interpreter.DataStorage.Instance.Set((Last.Interpreter.DataStorage.Category)int.Parse(a[1]), int.Parse(a[2]), int.Parse(a[3])); return "ok";
            case "getflag": return "" + Last.Interpreter.DataStorage.Instance.Get((Last.Interpreter.DataStorage.Category)int.Parse(a[1]), int.Parse(a[2]));
            case "savepath": return SaveSlotManager.Instance().GetSavePath();
            case "chests": return string.Join("\n", UnityEngine.Object.FindObjectsOfType(Il2CppInterop.Runtime.Il2CppType.Of<Last.Entity.Field.FieldTresureBox>()).Select(o => o.Cast<Last.Entity.Field.FieldTresureBox>()).Select(b => $"chest flag={b.tresureBoxProperty.FlagId} item={b.tresureBoxProperty.ContentId}x{b.tresureBoxProperty.ContentNum} open={b.isOpen} taken={Progress.IsTaken(b)} pos={b.transform.localPosition}"));
            case "split": return coop.Split?.Describe() ?? "off";
            case "shot": ScreenCapture.CaptureScreenshot(a[1]); return "ok";
            case "bosses": {
                var mm = Last.Data.Master.MasterManager.Instance; var mons = mm.GetList<Last.Data.Master.Monster>(); var o = new System.Text.StringBuilder();
                foreach (var kv in mm.GetList<Last.Data.Master.MonsterParty>()) {
                    var p = kv.Value; var ids = new[] { p.Monster1, p.Monster2, p.Monster3, p.Monster4, p.Monster5, p.Monster6 }.Where(i => i > 0).ToArray();
                    if (ids.Any(i => mons.ContainsKey(i) && mons[i].IsBoss())) o.Append($"party {p.Id} bg={p.BattleBackgroundAssetId} script={p.ScriptNameId} noesc={p.NotEscape}: " + string.Join(" ", ids.Select(i => $"{i}/hp{mons[i].Hp}/b{mons[i].Boss}/gil{mons[i].Gill}/drop{mons[i].DropRate}:{mons[i].DropContentId1}")) + "\n");
                }
                return o.ToString();
            }
            case "fight": coop.Controller.mapHandle.TryCast<Last.Map.FieldController>().Last_Map_IMapEncounter_ExcuteEncount(Last.Data.Master.MasterManager.Instance.GetData<Last.Data.Master.MonsterParty>(int.Parse(a[1])), a.Length > 2 ? int.Parse(a[2]) : 1); return "ok";
            case "battle": {
                var b = Last.Battle.BattlePlugManager.Instance(); if (b == null || !b.IsBattle()) return "no battle";
                var c = Party.Find<Last.Battle.BattleController>();
                return $"party={b.MonsterParty?.Id} state={c?.stateMachine?.Current} result={b.BattleEndJugment.resultType} " + string.Join(" ", b.GetPlayerUnits().Select(u => $"P[{u.GetOwnedCharacterData()?.Name} {u.BattleUnitDataInfo.Parameter.CurrentHP}]").Concat(b.GetEnemyUnits().Select(u => $"E[{u.UniqueId} m{u.GetMonster().Id} {u.BattleUnitDataInfo.Parameter.CurrentHP}/{u.BattleUnitDataInfo.Parameter.ConfirmedMaxHp()} base={u.BattleUnitDataInfo.Parameter.BaseMaxHp} dead={Last.Battle.BattleUtility.IsNotFight(u)}]")).Concat(b.GetDustEnemyUnits().Select(u => $"D[{u.UniqueId} m{u.GetMonster().Id}]")));
            }
            case "texts": return string.Join("\n", UnityEngine.Object.FindObjectsOfType(Il2CppInterop.Runtime.Il2CppType.Of<UnityEngine.UI.Text>()).Select(o => o.Cast<UnityEngine.UI.Text>()).Where(t => t.text.Length > 2 && (a.Length < 2 || t.text.Contains(string.Join(" ", a.Skip(1))))).Select(t => { var o = ""; for (var x = t.transform; x != null; x = x.parent) o = "/" + x.name + o; return $"{t.text.Replace("\n", " ")} <- {o}"; }));
            case "lineup": { // who walks in this copy's own party
                for (int at = 0; at < 4; at++) CorpsClient.Instance().SetSlot(UserDataManager.CorpsSlot.Slot1, at, at + 1 < a.Length ? int.Parse(a[at + 1]) : 0, Last.Defaine.User.CorpsId.Front);
                return "ok";
            }
            case "speed": Time.timeScale = float.Parse(a[1], System.Globalization.CultureInfo.InvariantCulture); return "ok";
            case "units": { // enemies: uid,monster,hp,max,gone
                var b = Last.Battle.BattlePlugManager.Instance(); if (b == null || !b.IsBattle()) return "no battle";
                return $"{b.MonsterParty?.Id} {b.BattleEndJugment.resultType} " + string.Join(" ", b.GetEnemyUnits().Select(u => $"{u.UniqueId},{u.GetMonster().Id},{u.BattleUnitDataInfo.Parameter.CurrentHP},{u.BattleUnitDataInfo.Parameter.BaseMaxHp},{(Last.Battle.BattleUtility.IsNotFight(u) ? 1 : 0)}"));
            }
            case "stick": stick = true; grabbed = null; return "ok";
            case "enable": Last.Battle.BattlePlugManager.Instance().BattleEndJugment.SetEnabled(a[1] == "1"); return "ok";
            case "gate": { // what the final battle's script waits for before the next round
                var ds = Last.Interpreter.DataStorage.Instance; var x = Last.Battle.BattlePlugManager.Instance()?.BattleActExection; var core = Last.Interpreter.Integrator.Instance.mainCore;
                string L(int i) { try { return "" + ds.Get((Last.Interpreter.DataStorage.Category)11, i); } catch { return "x"; } }
                return $"locals={string.Join(",", Enumerable.Range(0, 6).Select(L))} reraise={Last.Battle.BattleUtility.IsActiveReraisePlayer()} staging={Last.Battle.BattleUtility.IsStagingEnd()} act={x?.actFunction?.GetIl2CppType().Name} enabled={Last.Battle.BattlePlugManager.Instance()?.BattleEndJugment.isEnabled} "
                    + string.Join(" ", Last.Battle.BattlePlugManager.Instance().GetPlayerUnits().Select(u => $"P[{u.BattleUnitDataInfo.Parameter.CurrentHP}:{string.Join(",", u.BattleUnitDataInfo.Parameter.CurrentConditionList.ToArray().Select(c => c.Id))}]"));
            }
            case "judge": { // why a battle does or doesn't end
                var b = Last.Battle.BattlePlugManager.Instance(); if (b == null || !b.IsBattle()) return "no battle";
                var x = b.BattleActExection; var j = b.BattleEndJugment; var d = x.InStagingBattleActData;
                string Act(Last.Battle.BattleActData q) => q == null ? "-" : $"{(q.AttackUnitData?.TryCast<Last.Battle.BattleEnemyData>() is { } e ? "E" + e.UniqueId : "P")}:cmd{q.Command?.Id}:{q.CurrentActType}:hp{q.AttackUnitData?.BattleUnitDataInfo.Parameter.CurrentHP}";
                return $"judge={j.resultType} enabled={j.isEnabled} type={j.CurrentEndJugmentType} act={x.nowState} staging={Act(d)} stack={string.Join(" ", x.BattleActDataStack.ToArray().Select(Act))} interrupt={string.Join(" ", x.BattleActDataStackInterrupt.ToArray().Select(Act))} on={x.isEnabled} empty={x.IsEmptyActStack()} msg={x.isViewMes} stop={x.isStopStartAct} blank={x.isBlank} timestop={b.ElapsedTimeStop} scale={Time.timeScale}\n"
                    + string.Join("\n", b.GetEnemyUnits().Select(u => $"{u.UniqueId} m{u.GetMonster().Id} hp{u.BattleUnitDataInfo.Parameter.CurrentHP} notfight={Last.Battle.BattleUtility.IsNotFight(u)} ends={Last.Systems.ConditionUtility.IsBattleEndByUnit(u.BattleUnitDataInfo.Parameter)} final={x.IsStackActFinalByUnit(u)} cond=" + string.Join(",", u.BattleUnitDataInfo.Parameter.CurrentConditionList.ToArray().Select(c => c.Id))));
            }
            case "cut": { // takes this percentage of their full HP from every enemy, but leaves at least a[2]
                foreach (var u in Last.Battle.BattlePlugManager.Instance().GetEnemyUnits()) { var q = u.BattleUnitDataInfo.Parameter; int least = int.Parse(a[2]); if (q.CurrentHP > least) q.CurrentHP = Math.Max(least, q.CurrentHP - q.BaseMaxHp * int.Parse(a[1]) / 100); }
                return "ok";
            }
            case "ehp": { var u = Last.Battle.BattlePlugManager.Instance().GetEnemyUnits()[int.Parse(a[1])]; u.BattleUnitDataInfo.Parameter.CurrentHP = int.Parse(a[2]); Last.Battle.BattleUtility.CreateDamageView(u, 1234, false, false); return "ok"; }
            case "ecol": Last.Battle.BattlePlugManager.Instance().BattleConditionController.InterruptAddCondition(Last.Battle.BattlePlugManager.Instance().GetEnemyUnits()[int.Parse(a[1])], (Last.Defaine.ConditionType)int.Parse(a[2])); return "ok";
            case "emax": { var u = Last.Battle.BattlePlugManager.Instance().GetEnemyUnits()[int.Parse(a[1])]; u.BattleUnitDataInfo.Parameter.BaseMaxHp *= int.Parse(a[2]); u.BattleUnitDataInfo.Parameter.CurrentHP *= int.Parse(a[2]); return "ok"; }
            case "php": foreach (var u in Last.Battle.BattlePlugManager.Instance().GetPlayerUnits()) u.BattleUnitDataInfo.Parameter.CurrentHP = int.Parse(a[1]); return "ok";
            case "pcol": foreach (var u in Last.Battle.BattlePlugManager.Instance().GetPlayerUnits()) { u.BattleUnitDataInfo.Parameter.CurrentHP = 0; Last.Battle.BattlePlugManager.Instance().BattleConditionController.InterruptAddCondition(u, Last.Defaine.ConditionType.UnableFight); } return "ok";
            case "force": Last.Battle.BattlePlugManager.Instance().BattleEndJugment.resultType = (Last.Battle.BattleEndJugment.ResultType)int.Parse(a[1]); return "ok";
            case "efight": coop.Controller.eventHandle.Cast<Last.Map.EventProcedure>().Last_Map_IEventAccessor_EventEncountBoss(Last.Data.Master.MasterManager.Instance.GetData<Last.Data.Master.MonsterParty>(int.Parse(a[1])), Vector2.zero, int.Parse(a[2])); return "ok";
            case "mode": coop.Bosses.SetMode((Bosses.Mode)int.Parse(a[1]), (Bosses.Share)int.Parse(a[2])); return "ok";
            case "steps": { var l = coop.Controller.mapHandle.TryCast<Last.Map.FieldController>().encountLot; if (a.Length > 1) l.subtractSteps = int.Parse(a[1]); if (a.Length > 2) l.moveCounter = int.Parse(a[2]); return $"on={l.IsEnable()} ready={l.IsReady()} table={l.encountInfo?.GetIl2CppType().Name} moved={l.moveCounter} subtract={l.subtractSteps}"; }
            case "bare": { // the game without us, except for controllers and the save folder
                Bare = true;
                HarmonyLib.Harmony.UnpatchID("ffvi.coop");
                new HarmonyLib.Harmony("ffvi.coop.bare").CreateClassProcessor(typeof(Saves)).Patch();
                return "patched=" + string.Join(",", HarmonyLib.Harmony.GetAllPatchedMethods().Where(m => HarmonyLib.Harmony.GetPatchInfo(m)?.Owners.Count > 0).Select(m => m.Name));
            }
            case "menu": {
                var ui = UnityEngine.Object.FindObjectOfType<Last.UI.KeyInput.BattleMenuController>();
                if (ui == null) return "no menu";
                var ci = ui.commandInputController;
                return $"menu={ui.stateMachine?.Current} auto={ui.IsAuto} pause={ui.IsPause} show={ui.IsShow} waiting={ui.IsWaiting()} force={ui.IsForceWaiting()} input={(ci == null ? "none" : ci.gameObject.activeInHierarchy.ToString())} target={ui.SelectedTarget?.ownedCharacterData?.Name}";
            }
            case "scripts": { // copies the game's map scripts to a local folder, to look up scenes
                int n = 0;
                foreach (var b in AssetBundle.GetAllLoadedAssetBundles_Native()) {
                    if (!b.name.Contains("map_script")) continue;
                    foreach (var o in b.LoadAllAssets(Il2CppInterop.Runtime.Il2CppType.Of<TextAsset>())) { var t = o.Cast<TextAsset>(); File.WriteAllText(a[1] + "/" + t.name + ".json", t.text); n++; }
                }
                return n + " scripts; bundles=" + string.Join(",", AssetBundle.GetAllLoadedAssetBundles_Native().Select(b => b.name).Where(x => x.Contains("script")));
            }
            case "maps": {
                var mm = Last.Data.Master.MasterManager.Instance; var o = new System.Text.StringBuilder();
                foreach (var kv in mm.GetList<Last.Data.Master.Map>()) { var m = kv.Value; o.Append($"{m.Id} {m.AssetName} script={m.ScriptId} area={m.AreaId} title={MessageManager.Instance.GetMessage(m.MapTitle)}\n"); }
                foreach (var kv in mm.GetList<Last.Data.Master.Script>()) o.Append($"SCRIPT {kv.Value.Id} {kv.Value.ScriptName}\n");
                return o.ToString();
            }
            case "run": { var i = Last.Interpreter.Integrator.Instance; if (a.Length > 2) { i.ReserveScript(a[1]); return "reserved"; } return "" + i.ChangeScript(a[1], false, false); }
            case "corps": { var u = UserDataManager.Instance(); var o = $"active={u.CorpsSlotIndex}"; foreach (var kv in u.corpsSlots) o += $" [{kv.Key}: {string.Join(",", kv.Value.ToArray().Select(c => c.CharacterId))}]"; return o; }
            case "rides": return string.Join("\n", UserDataManager.Instance().OwnedTransportationList.ToArray().Select(t => $"{t.Id} map={t.MapId} pos={t.Position} enable={t.Enable}"));
            case "watch": watch = Time.unscaledTime + float.Parse(a[1]); return "ok";
            case "near": return string.Join(" ", new byte[] { 0, 1, 2, 3 }.Select(i => $"{i}:{coop.Others.IsNear(i)}"));
            case "hps": return string.Join(" ", UserDataManager.Instance().corpsList.ToArray().Select(c => UserDataManager.Instance().OwnedCharacterList.ToArray().FirstOrDefault(o => o.Id == c.CharacterId)).Where(o => o != null).Select(o => $"{o.Name}={o.Parameter.CurrentHP}/{string.Join("+", o.Parameter.CurrentConditionList.ToArray().Select(x => x.Id))}"));
            case "boss": return coop.Bosses.Describe();
            case "abilities": { // every spell and the like with its name, kind and conditions
                var mm = Last.Data.Master.MasterManager.Instance; var o = new System.Text.StringBuilder(); var g = mm.GetList<Last.Data.Master.ConditionGroup>(); var cs = mm.GetList<Last.Data.Master.Condition>();
                foreach (var kv in mm.GetList<Last.Data.Master.Ability>()) {
                    var x = kv.Value; var c = ""; foreach (var q in g) if (q.Value.GroupId == x.ConditionGroupId) c += $"{q.Value.ConditionId}/{(cs.ContainsKey(q.Value.ConditionId) ? cs[q.Value.ConditionId].ConditionType : 0)} ";
                    o.Append($"{x.Id} {Last.Systems.ContentUtitlity.GetAbilityName(x)} type={x.TypeId} system={x.SystemId} range={x.BattleRengeId} value={x.StandardValue} cond={c}\n");
                }
                foreach (var kv in mm.GetList<Last.Data.Master.Command>()) o.Append($"COMMAND {kv.Value.Id} {MessageManager.Instance.GetMessage(kv.Value.MesIdName)}\n");
                return o.ToString();
            }
            case "functions": { // what the spells and items for one's own side do: id, name, functions and their values
                var mm = Last.Data.Master.MasterManager.Instance; var o = new System.Text.StringBuilder(); var fs = mm.GetList<Last.Data.Master.Function>();
                string F(int g) { var x = g > 0 ? mm.GetData<Last.Data.Master.FunctionGroup>(g) : null; string T(int id, int a1, int b1, int c1) => id > 0 ? $" f{id}(type {(fs.ContainsKey(id) ? fs[id].TypeId : -1)}):{a1},{b1},{c1}" : ""; return x == null ? "none" : T(x.Function1Id, x.Function1Value1, x.Function1Value2, x.Function1Value3) + T(x.Function2Id, x.Function2Value1, x.Function2Value2, x.Function2Value3) + T(x.Function3Id, x.Function3Value1, x.Function3Value2, x.Function3Value3); }
                foreach (var kv in mm.GetList<Last.Data.Master.Ability>()) { var x = kv.Value; if (x.Id < 450 && x.SystemId is 1 or 2) o.Append($"A{x.Id} {Last.Systems.ContentUtitlity.GetAbilityName(x)} sys={x.SystemId} range={x.BattleRengeId}{F(x.BattleFunctionGroupId)}\n"); }
                foreach (var kv in mm.GetList<Last.Data.Master.Item>()) { var x = kv.Value; o.Append($"I{x.Id} {Last.Systems.ContentUtitlity.GetMesIdItemName(x)} range={x.BattleRengeId}{F(x.BattleFunctionGroupId)}\n"); }
                foreach (var kv in mm.GetList<Last.Data.Master.Condition>()) o.Append($"C{kv.Value.Id} type={kv.Value.ConditionType} {(Last.Defaine.ConditionType)kv.Value.ConditionType} group={kv.Value.ConditionGroupId}\n");
                foreach (var kv in mm.GetList<Last.Data.Master.ConditionGroup>()) o.Append($"G{kv.Value.GroupId} {kv.Value.ConditionId}\n");
                return o.ToString();
            }
            case "cast": case "use": { // cast ABILITY WHO TARGET|all|enemy [COMMAND]; use ITEM WHO TARGET|all
                var b = Last.Battle.BattlePlugManager.Instance(); var mm = Last.Data.Master.MasterManager.Instance; var us = b.GetPlayerUnits();
                var by = us[int.Parse(a[2])].Cast<Last.Battle.BattleUnitData>(); bool all = a[3] == "all", foe = a[3] == "enemy";
                Last.Battle.BattleUnitData[] on = all ? us.Select(u => u.Cast<Last.Battle.BattleUnitData>()).ToArray() : foe ? new[] { b.GetEnemyUnits()[0].Cast<Last.Battle.BattleUnitData>() } : new[] { us[int.Parse(a[3])].Cast<Last.Battle.BattleUnitData>() };
                var to = new Il2CppInterop.Runtime.InteropTypes.Arrays.Il2CppReferenceArray<Last.Battle.BattleUnitData>(on);
                var tt = all ? Last.Battle.BattleActData.TargetType.AllMember : foe ? Last.Battle.BattleActData.TargetType.SingleEnemy : Last.Battle.BattleActData.TargetType.SingleMember;
                Last.Battle.BattleActData act;
                if (a[0] == "use") {
                    var l = new Il2CppSystem.Collections.Generic.List<Last.Data.User.OwnedItemData>(); l.Add(UserDataManager.Instance().SearchOwnedItem(int.Parse(a[1])));
                    act = new Last.Battle.BattleActData(by, to, mm.GetData<Last.Data.Master.Command>(a.Length > 4 ? int.Parse(a[4]) : 3), l, Last.Battle.BattleActData.ActType.Normal, tt, default, false);
                } else {
                    var l = new Il2CppSystem.Collections.Generic.List<Last.Data.Master.Ability>(); l.Add(mm.GetData<Last.Data.Master.Ability>(int.Parse(a[1])));
                    act = new Last.Battle.BattleActData(by, to, mm.GetData<Last.Data.Master.Command>(a.Length > 4 ? int.Parse(a[4]) : 5), l, Last.Battle.BattleActData.ActType.Normal, tt, default, default, 0, false);
                }
                b.BattleActExection.SetBattleActData(act); return "ok";
            }
            case "conds": return string.Join(" ", Last.Battle.BattlePlugManager.Instance().GetPlayerUnits().Select(u => $"{u.GetOwnedCharacterData()?.Name}={u.BattleUnitDataInfo.Parameter.CurrentHP}/{u.BattleUnitDataInfo.Parameter.ConfirmedMaxHp()}[{string.Join(",", u.BattleUnitDataInfo.Parameter.CurrentConditionList.ToArray().Select(c => $"{c.Id}:{(Last.Defaine.ConditionType)c.ConditionType}"))}]"));
            case "addcond": Last.Battle.BattlePlugManager.Instance().BattleConditionController.InterruptAddCondition(Last.Battle.BattlePlugManager.Instance().GetPlayerUnits()[int.Parse(a[1])], (Last.Defaine.ConditionType)int.Parse(a[2])); return "ok";
            case "wear": { // takes everything off this character, or the best there is with a[2]=1, as the menu does
                var w = new OwnedCharacterClient(); if (a[2] == "1") w.SetStrongestEquip(int.Parse(a[1])); else w.RemoveEquipOfTargetSlot(int.Parse(a[1]), (Last.Defaine.EquipSlotType)(a[2] == "0" ? 4 : int.Parse(a[2]))); return "ok";
            }
            case "summons": return string.Join(",", UserDataManager.Instance().OwnedMagicStoneList.ToArray().OrderBy(i => i));
            case "member": new OwnedCharacterClient().SetEnableCorps(int.Parse(a[1]), a[2] == "1"); return "ok";
            case "exp": return string.Join(" ", UserDataManager.Instance().OwnedCharacterList.ToArray().Where(c => c.IsEnableCorps).Select(c => $"{c.Id}={c.CurrentExp}"));
            case "roster": return coop.Roster.Test(a, coop.Controller);
            case "keys": { var o = ""; foreach (var kv in Il2CppSystem.Input.InputDeviceUtility.keyboardDefaultKey) o += $"{kv.Key}={kv.Value} "; o += "| "; foreach (var kv in Il2CppSystem.Input.InputDeviceUtility.XboxDefaultKey) o += $"{kv.Key}={kv.Value} "; return o; }
            default: return "unknown";
        }
    }
}
#endif
