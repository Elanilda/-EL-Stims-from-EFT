using System.Collections.Generic;
using System.Linq;
using System.Reflection.Emit;
using HarmonyLib;
using UnityEngine;
using Verse;

namespace RimWorld
{
    // ============================================================
    // Harmony补丁: 针剂接入成瘾品方案的行为与UI控制
    // 针剂仅作为药物方案中"携带数量调节"条目存在,
    // 不存在任何自动使用途径(满足依赖、娱乐目的、计划服用)。
    //
    // 拦截清单:
    // 1. AllowedToTakeScheduledEver Postfix: 针剂恒false, 掐断定时服用链
    //    (AllowedToTakeScheduledNow/ShouldTryToTakeScheduledNow/
    //     JobGiver_TakeDrugsForDrugPolicy 均经由该方法判定)
    // 2. AllowedToTakeToInventory Prefix: 针剂忽略allowScheduled
    //    (原版逻辑: allowScheduled=true时直接返回false, 会停止自动补货携带,
    //     需防御旧存档遗留勾选导致补货失效)
    // 3. WillIngestFromInventoryNow Prefix: 针剂返回false,
    //    移除征召状态下背包栏"服用"gizmo与装备页"消耗"按钮
    // 4. DoEntryRow Transpiler: 针剂行不绘制"定时"复选框, 并强制重置勾选状态
    //
    // "自主治疗"列(针剂自动使用开关, 位于"定时"列右半区):
    // 5. CalculateColumnsWidths Postfix: 定时列宽36→72, 右半区扩为"自主治疗"列,
    //    并缓存列宽供列头/行内补绘定位
    // 6. DoColumnLabels Postfix: 在新列位置绘制"自主治疗"列头(文字+提示)
    // 7. DoEntryRow Transpiler(扩展): SelectedPolicy作为额外实参传入helper,
    //    针剂行的"自主治疗"复选框绘制于新列, 读写EL_AutoTreatState(方案级持久化)
    //
    // 无需补丁的路径(已天然安全):
    // - 地面/背包右键"服用": ingestible.showIngestFloatOption=false(基类XML已设),
    //   FloatMenuOptionProvider_Ingest 对此类def直接返回null
    // - 药物暴食精神崩溃(JobGiver_BingeDrug): 只认CompDrug的chemical, 针剂未设chemical
    // - AI战斗自动用药(JobGiver_TakeCombatEnhancingDrug):
    //   要求CompProperties_Drug.isCombatEnhancingDrug=true, 空CompDrug默认false
    // - 化学品需求满足(JobGiver_SatisfyChemicalNeed): 需要对应chemical需求, 针剂没有
    // ============================================================
    public static class EL_DrugPolicy
    {
        /// <summary>
        /// 判断def是否参与本mod的针剂管理界面:
        /// 1. 带EL_CompProperties_EFTStims标记组件的针剂;
        /// 2. 挂EL_DefModExtension_StimAutoUse的物品(如SFEA金星/AI-2:
        ///    参与自主治疗但无注射组件, 不进统一注射菜单)
        /// </summary>
        public static bool IsStimDef(ThingDef def)
        {
            return def != null
                && (def.GetCompProperties<EL_CompProperties_EFTStims>() != null
                    || def.GetModExtension<EL_DefModExtension_StimAutoUse>() != null);
        }

        // ------------------------------------------------------------
        // 定时服用链的源头恒为false
        // AllowedToTakeScheduledNow 与 ShouldTryToTakeScheduledNow 内部
        // 都会先调用本方法, 因此一个补丁即可掐断整条定时服用链
        // ------------------------------------------------------------
        [HarmonyPatch(typeof(Pawn_DrugPolicyTracker), nameof(Pawn_DrugPolicyTracker.AllowedToTakeScheduledEver))]
        public static class Patch_AllowedToTakeScheduledEver
        {
            public static void Postfix(ThingDef thingDef, ref bool __result)
            {
                if (__result && IsStimDef(thingDef))
                {
                    __result = false;
                }
            }
        }

        // ------------------------------------------------------------
        // 防御: 针剂忽略allowScheduled, 保证"携带补货"始终可用
        // 原版语义: 勾选定时的药物改由定时链直接从库存领取, 不再搬入背包。
        // 针剂没有定时服用, 必须始终按takeToInventory补货
        // ------------------------------------------------------------
        [HarmonyPatch(typeof(Pawn_DrugPolicyTracker), nameof(Pawn_DrugPolicyTracker.AllowedToTakeToInventory))]
        public static class Patch_AllowedToTakeToInventory
        {
            public static bool Prefix(Pawn_DrugPolicyTracker __instance, ThingDef thingDef, ref bool __result)
            {
                if (!IsStimDef(thingDef))
                {
                    return true; // 非针剂走原版逻辑
                }
                DrugPolicy policy = __instance.CurrentPolicy;
                if (policy == null || __instance.pawn?.inventory == null)
                {
                    __result = false;
                    return false;
                }
                DrugPolicyEntry entry = policy[thingDef];
                // 与原版逻辑一致, 但跳过allowScheduled检查
                // (针剂drugCategory=Medical, 原版的IsNonMedicalDrug/CanTakeDrug检查不适用)
                __result = entry.takeToInventory > 0
                    && !__instance.pawn.inventory.innerContainer.Contains(thingDef);
                return false;
            }
        }

        // ------------------------------------------------------------
        // 防御: 背包内"服用"入口全部对针剂关闭
        // 覆盖: 征召状态下背包栏gizmo(Pawn_InventoryTracker.GetGizmos)、
        // 装备页消耗按钮(ITab_Pawn_Gear)等所有经由该方法的调用点
        // ------------------------------------------------------------
        [HarmonyPatch(typeof(FoodUtility), nameof(FoodUtility.WillIngestFromInventoryNow))]
        public static class Patch_WillIngestFromInventoryNow
        {
            public static bool Prefix(Thing inv, ref bool __result)
            {
                if (IsStimDef(inv?.def))
                {
                    __result = false;
                    return false;
                }
                return true;
            }
        }

        // ------------------------------------------------------------
        // 药物方案界面中针剂行不绘制"计划服用"复选框
        // Transpiler把 Widgets.Checkbox(ref entry.allowScheduled) 调用
        // 替换为下方辅助方法: 针剂行不绘制并强制重置勾选
        // (allowScheduled=false 同时保证携带补货不受旧存档遗留勾选影响)
        // ------------------------------------------------------------
        [HarmonyPatch(typeof(Dialog_ManageDrugPolicies), "DoEntryRow")]
        public static class Patch_DoEntryRow_HideScheduledCheckbox
        {
            public static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions)
            {
                // 目标重载: Widgets.Checkbox(float x, float y, ref bool checkOn, float size,
                //                            bool disabled, bool paintable,
                //                            Texture2D texChecked, Texture2D texUnchecked)
                // 可选参数在IL调用点会补齐全部实参, 故按完整8参数签名精确匹配
                var checkbox = AccessTools.Method(typeof(Widgets), nameof(Widgets.Checkbox),
                    new[]
                    {
                        typeof(float),
                        typeof(float),
                        typeof(bool).MakeByRefType(),
                        typeof(float),
                        typeof(bool),
                        typeof(bool),
                        typeof(Texture2D),
                        typeof(Texture2D)
                    });
                var allowScheduled = AccessTools.Field(typeof(DrugPolicyEntry), nameof(DrugPolicyEntry.allowScheduled));
                // 基类Dialog_ManagePolicies<DrugPolicy>.SelectedPolicy属性getter,
                // 作为额外实参传给helper(裁定: helper签名直接收DrugPolicy)
                var selectedPolicyGetter = AccessTools.PropertyGetter(typeof(Dialog_ManageDrugPolicies), "SelectedPolicy");
                var helper = AccessTools.Method(typeof(Patch_DoEntryRow_HideScheduledCheckbox), nameof(CheckboxScheduled));
                // 兜底守卫: 任一符号查找失败时保留原方法体并记红字,
                // 保证补丁失败不阻塞游戏启动(代价仅是"定时"复选框未被隐藏)
                if (checkbox == null || allowScheduled == null || helper == null || selectedPolicyGetter == null)
                {
                    Log.Error("[EL]Stims: DoEntryRow transpiler symbol lookup failed, scheduled-checkbox patch skipped.");
                    return instructions;
                }
                var codes = instructions.ToList();
                int inspected = 0;
                int replaced = 0;

                for (int i = 0; i < codes.Count; i++)
                {
                    // 匹配Widgets.Checkbox调用点: 精确签名优先, 名称兜底
                    // (防重载MethodInfo实例比对失效; 是否为"定时"复选框由下方字段回溯把关)
                    var operand = codes[i].operand as System.Reflection.MethodInfo;
                    bool isCheckboxCall = codes[i].Calls(checkbox)
                        || (operand != null && operand.DeclaringType == typeof(Widgets)
                            && operand.Name == nameof(Widgets.Checkbox));
                    if (!isCheckboxCall) continue;
                    inspected++;

                    // 仅替换float版8参调用点(Vector2版7参栈形态不同, 不能用同一辅助方法接手)
                    if (operand.GetParameters().Length != 8)
                    {
                        Log.Warning("[EL]Stims: DoEntryRow has Widgets.Checkbox overload with "
                            + operand.GetParameters().Length + " params, skipped: " + operand);
                        continue;
                    }

                    // 向前搜索ldflda/ldfld entry.allowScheduled入参,
                    // 区分"定时"复选框与成瘾/娱乐两个复选框(它们用别的字段)
                    // 注: 原版以ldflda把字段引用传给ref参数;
                    //     Harmony 2.3.6的LoadsField默认模式不匹配ldflda(实测Ldflda->False),
                    //     故必须手动判定操作码, operand引用相等前提是加载同一Assembly-CSharp实例
                    bool isScheduledCheckbox = false;
                    for (int j = i - 1; j >= 0 && i - j <= 16; j--)
                    {
                        var opcode = codes[j].opcode;
                        if ((opcode == OpCodes.Ldflda || opcode == OpCodes.Ldfld)
                            && ReferenceEquals(codes[j].operand, allowScheduled))
                        {
                            isScheduledCheckbox = true;
                            break;
                        }
                    }
                    if (!isScheduledCheckbox) continue;
                    replaced++;

                    // 注入entry(DoEntryRow第3个参数)与SelectedPolicy作为helper末尾两个实参
                    codes.Insert(i, new CodeInstruction(OpCodes.Ldarg_2));                            // entry
                    codes.Insert(i + 1, new CodeInstruction(OpCodes.Ldarg_0));                        // this(DoEntryRow实例)
                    codes.Insert(i + 2, new CodeInstruction(OpCodes.Callvirt, selectedPolicyGetter)); // SelectedPolicy
                    i += 3;
                    var original = codes[i];
                    codes[i] = new CodeInstruction(OpCodes.Call, helper);
                    foreach (var label in original.labels)
                    {
                        codes[i].labels.Add(label);
                    }
                }

                // 诊断: 启动时输出匹配结果, 用于定位"定时复选框隐藏未生效"类问题
                Log.Message("[EL]Stims: DoEntryRow transpiler done, " + inspected
                    + " Checkbox call(s) inspected, " + replaced + " scheduled checkbox(es) hidden.");
                if (replaced == 0)
                {
                    Log.Warning("[EL]Stims: scheduled checkbox NOT hidden (0 replacements), matching failed.");
                }
                return codes;
            }

            // 签名与Widgets.Checkbox(float, float, ref bool, float, bool, bool, Texture2D, Texture2D)一致
            // (可选参数在IL调用点会补齐全部实参), 末尾追加entry与SelectedPolicy
            // 返回值void(1.6/1.7原版Checkbox同签名, 实测均返回void, 无栈差异)
            public static void CheckboxScheduled(float x, float y, ref bool checkOn, float size, bool disabled, bool paintable,
                Texture2D texChecked, Texture2D texUnchecked, DrugPolicyEntry entry, DrugPolicy policy)
            {
                if (entry?.drug != null && IsStimDef(entry.drug))
                {
                    checkOn = false; // 强制重置, 清理旧存档遗留的勾选
                    // 针剂行不绘制"定时"复选框, 改在定时列右半区(新列)绘制"自主治疗"复选框
                    // (列头补绘与列宽扩列均依赖CalculateColumnsWidths补丁, 未生效时不绘制防错位)
                    if (Patch_CalculateColumnsWidths_AutoTreatColumn.ColumnExtensionActive)
                    {
                        // 1.7: Widgets.Checkbox重载返回void, 用状态变化检测点击
                        bool autoTreat = EL_AutoTreatState.IsEnabled(policy, entry.drug);
                        bool before = autoTreat;
                        Widgets.Checkbox(x + 36f, y, ref autoTreat, size, disabled, paintable, texChecked, texUnchecked);
                        if (autoTreat != before)
                        {
                            EL_AutoTreatState.Set(policy, entry.drug, autoTreat);
                        }
                    }
                    return;
                }
                Widgets.Checkbox(x, y, ref checkOn, size, disabled, paintable, texChecked, texUnchecked);
            }
        }

        // ------------------------------------------------------------
        // "自主治疗"列宽: 定时列36→72, 右半区(36px)扩为自主治疗列
        // 列头与行内绘制均依赖本补丁, 失效时经ColumnExtensionActive联动禁用
        // 同时缓存列宽, 供列头补绘定位(界面单线程, 每次调用后缓存即为本帧最新值)
        // ------------------------------------------------------------
        [HarmonyPatch(typeof(Dialog_ManageDrugPolicies), "CalculateColumnsWidths")]
        public static class Patch_CalculateColumnsWidths_AutoTreatColumn
        {
            // 列宽缓存(定位用: 自主治疗列x = 行起点 + 图标 + 药名 + 携带 + 成瘾 + 娱乐 + 36)
            public static float CachedDrugIconWidth;

            public static float CachedDrugNameWidth;

            public static float CachedTakeToInventoryWidth;

            public static float CachedAddictionWidth;

            public static float CachedAllowJoyWidth;

            // 本补丁是否生效(转译helper与列头补绘据此联动禁用)
            public static bool ColumnExtensionActive;

            public static void Postfix(ref float scheduledWidth, float drugIconWidth, float drugNameWidth,
                float addictionWidth, float allowJoyWidth, float takeToInventoryWidth)
            {
                scheduledWidth += 36f;
                CachedDrugIconWidth = drugIconWidth;
                CachedDrugNameWidth = drugNameWidth;
                CachedTakeToInventoryWidth = takeToInventoryWidth;
                CachedAddictionWidth = addictionWidth;
                CachedAllowJoyWidth = allowJoyWidth;
                ColumnExtensionActive = true;
            }
        }

        // ------------------------------------------------------------
        // "自主治疗"列头: 在定时列图标右侧的新列位置绘制文字与提示
        // (原版列头为图标, 此处用小字号文字, 避免新增贴图资源)
        // ------------------------------------------------------------
        [HarmonyPatch(typeof(Dialog_ManageDrugPolicies), "DoColumnLabels")]
        public static class Patch_DoColumnLabels_AutoTreatHeader
        {
            public static void Postfix(Rect rect)
            {
                if (!Patch_CalculateColumnsWidths_AutoTreatColumn.ColumnExtensionActive) return;
                float x = rect.x + Patch_CalculateColumnsWidths_AutoTreatColumn.CachedDrugNameWidth
                    + Patch_CalculateColumnsWidths_AutoTreatColumn.CachedDrugIconWidth
                    + Patch_CalculateColumnsWidths_AutoTreatColumn.CachedTakeToInventoryWidth
                    + Patch_CalculateColumnsWidths_AutoTreatColumn.CachedAddictionWidth
                    + Patch_CalculateColumnsWidths_AutoTreatColumn.CachedAllowJoyWidth + 36f;
                Rect colRect = new Rect(x, rect.y, 36f, rect.height);
                // 与原版逐参数一致: 图标锚定列底(yMax-24)靠左, 整张贴图StretchToFill拉伸到24x24
                // (原版DoColumnLabels: new Rect(x, rect.yMax - 24f, 24f, 24f) + GUI.DrawTexture默认ScaleMode)
                Texture2D icon = ContentFinder<Texture2D>.Get("UI/Icons/DrugPolicy/EL_AutoTreat", false);
                if (icon != null)
                {
                    Rect iconRect = new Rect(colRect.x, rect.yMax - 24f, 24f, 24f);
                    GUI.DrawTexture(iconRect, icon);
                }
                else
                {
                    // 图标缺失兜底: 绘制文字(小字号)
                    GameFont fontBefore = Text.Font;
                    TextAnchor anchorBefore = Text.Anchor;
                    Text.Font = GameFont.Tiny;
                    Text.Anchor = TextAnchor.MiddleCenter;
                    Widgets.Label(colRect, "EL_AutoTreatHeader".Translate());
                    Text.Anchor = anchorBefore;
                    Text.Font = fontBefore;
                }
                TooltipHandler.TipRegion(colRect, "EL_AutoTreatHeaderTip".Translate());
            }
        }
    }
}
