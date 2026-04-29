using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using HarmonyLib;
using Godot;
using MegaCrit.Sts2.Core.Runs;
using MegaCrit.Sts2.Core.Saves;
using MegaCrit.Sts2.Core.Saves.Runs;
using MegaCrit.Sts2.Core.Multiplayer.Game.Lobby;

namespace Sts2SaveTakeover.Patches;

public static class TakeoverHelper
{
    public static void DeepReplacePlayerId(object obj, ulong oldId, ulong newId, HashSet<object> visited = null)
    {
        if (obj == null) return;
        visited ??= new HashSet<object>();

        var type = obj.GetType();
        // 过滤掉基础类型，但不包括我们正在处理的对象本身
        if (type.IsPrimitive || type == typeof(string) || type.IsEnum || type.IsValueType) return;
        if (!visited.Add(obj)) return; // 防止循环引用死循环

        // 1. 处理字典 (Dictionary) 中的 Key 替换
        if (obj is IDictionary dict)
        {
            if (dict.Contains(oldId))
            {
                var val = dict[oldId];
                dict.Remove(oldId);
                dict[newId] = val;
                GD.Print($"[SaveTakeover] 数据修复: 替换了字典键 {oldId} -> {newId}");
            }
            // 继续遍历字典里的 Value
            foreach (var val in dict.Values)
            {
                DeepReplacePlayerId(val, oldId, newId, visited);
            }
            return;
        }

        // 2. 处理列表/数组 (IList) 中的元素替换
        if (obj is IList list)
        {
            for (int i = 0; i < list.Count; i++)
            {
                var item = list[i];
                // 如果列表里存的就是 ulong ID，直接原地替换
                if (item is ulong uval && uval == oldId)
                {
                    list[i] = newId;
                    GD.Print($"[SaveTakeover] 数据修复: 替换了列表元素 {oldId} -> {newId}");
                }
                else
                {
                    DeepReplacePlayerId(item, oldId, newId, visited);
                }
            }
            return;
        }

        // 3. 处理其他未覆盖的集合
        if (obj is IEnumerable enumerable)
        {
            foreach (var item in enumerable)
            {
                DeepReplacePlayerId(item, oldId, newId, visited);
            }
            return;
        }

        // 4. 反射修改普通对象的字段 (这是上次失败的罪魁祸首所在地)
        while (type != null && type != typeof(object))
        {
            var fields = AccessTools.GetDeclaredFields(type);
            foreach (var f in fields)
            {
                if (f.IsStatic) continue;

                // 【关键修复】：绝对不能跳过 ulong，必须精确拦截并替换！
                if (f.FieldType == typeof(ulong))
                {
                    try 
                    {
                        ulong val = (ulong)f.GetValue(obj);
                        if (val == oldId)
                        {
                            f.SetValue(obj, newId);
                            GD.Print($"[SaveTakeover] 数据修复: 替换了对象字段 [{f.Name}] {oldId} -> {newId}");
                        }
                    } 
                    catch { }
                }
                // 对于其他非基础类型的复杂对象，继续向内部深入挖掘
                else if (!f.FieldType.IsPrimitive && f.FieldType != typeof(string) && !f.FieldType.IsEnum)
                {
                    try 
                    {
                        var val = f.GetValue(obj);
                        DeepReplacePlayerId(val, oldId, newId, visited);
                    } 
                    catch { }
                }
            }
            type = type.BaseType;
        }
    }
}

// ==========================================
// 补丁 1：房主强行建房（读取存档时接管 1 号位）
// ==========================================
[HarmonyPatch(typeof(RunManager), nameof(RunManager.CanonicalizeSave))]
public static class RunManager_CanonicalizeSave_Patch
{
    [HarmonyPrefix]
    public static void Prefix(SerializableRun save, ulong localPlayerId)
    {
        if (save == null || save.Players == null || save.Players.Count == 0) return;

        bool weAreInSave = save.Players.Any(p => p != null && p.NetId == localPlayerId);

        if (!weAreInSave)
        {
            GD.Print($"[SaveTakeover] 警告: 当前 Steam ID ({localPlayerId}) 不在存档中。启动房主强制接管...");
            var originalHost = save.Players.FirstOrDefault(p => p != null);
            if (originalHost != null)
            {
                ulong oldId = originalHost.NetId;
                originalHost.NetId = localPlayerId;
                
                // 深度修复房主历史记录
                TakeoverHelper.DeepReplacePlayerId(save, oldId, localPlayerId);
                
                GD.Print($"[SaveTakeover] 房主接管成功！");
            }
        }
    }
}

// ==========================================
// 补丁 2：客机强行加入（房主大厅处理新连接时分配空位）
// ==========================================
[HarmonyPatch(typeof(LoadRunLobby), "OnConnectedToClientAsHost")]
public static class LoadRunLobby_GuestTakeover_Patch
{
    [HarmonyPrefix]
    public static void Prefix(LoadRunLobby __instance, ulong playerId)
    {
        var run = __instance.Run;
        if (run == null || run.Players == null) return;

        if (run.Players.Any(p => p != null && p.NetId == playerId)) return;

        var connectedIds = __instance.ConnectedPlayerIds;
        HashSet<ulong> connectingIds = new HashSet<ulong>();
        
        var connectingPlayersList = AccessTools.Field(typeof(LoadRunLobby), "_connectingPlayers").GetValue(__instance) as IEnumerable;
        if (connectingPlayersList != null)
        {
            foreach (var cp in connectingPlayersList)
            {
                var idField = AccessTools.Field(cp.GetType(), "id");
                if (idField != null)
                {
                    ulong cId = (ulong)idField.GetValue(cp);
                    connectingIds.Add(cId);
                }
            }
        }

        var freeSlot = run.Players.FirstOrDefault(p => 
            p != null && 
            !connectedIds.Contains(p.NetId) && 
            !connectingIds.Contains(p.NetId)
        );

        if (freeSlot != null)
        {
            ulong oldId = freeSlot.NetId;
            freeSlot.NetId = playerId;
            
            // 【核心修复】：客机连入时，对当前内存中的存档历史记录进行地毯式替换
            TakeoverHelper.DeepReplacePlayerId(run, oldId, playerId);
            
            GD.Print($"[SaveTakeover] 客机接管成功！新玩家 ({playerId}) 已无缝接管原离线玩家 ({oldId}) 的角色并修复了底层统计数据。");
        }
    }
}