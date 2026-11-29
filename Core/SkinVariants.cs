using System;
using System.Collections.Generic;
using HandsOverSkins.API;
using Jaws.Characters;
using UnityEngine;
using Il2CppInterop.Runtime.InteropTypes.Arrays;

namespace HandsOverSkins.Core;

/// <summary>
/// Random material variants. A skin can ship alternative material sets; one is picked on your machine when you
/// select the skin and again for every match. The pick travels over the network inside the skin number: variant i of
/// a skin is sent as ComputeSkinType(id + "#v" + i) (0 = the skin's own materials), the same way the Random card sends
/// the real skin it picked. Every client maps that number back to the skin plus a variant, so everyone sees the same
/// materials. Players without the skin get the character's default, as for any custom skin.
/// </summary>
internal static class SkinVariants
{
    private static readonly Dictionary<int, (CustomSkin skin, int variant)> _byNumber = new();
    private static readonly Dictionary<int, int> _pick = new();       // base skin number -> picked variant
    private static readonly Dictionary<int, int> _last = new();       // avoid the same pick twice in a row
    private static readonly Dictionary<IntPtr, (CharacterSkinLogic logic, CustomSkin skin, int variant)> _worn = new();
    private static readonly System.Random _rng = new();
    private static int _indexedSkins = -1;

    public static bool HasVariants(CustomSkin s) => s != null && s.MaterialVariants.Count > 0;

    /// <summary>Number sent over the network for variant <paramref name="variant"/> of a skin.</summary>
    public static ESkinType Number(CustomSkin skin, int variant) => (ESkinType)SkinAPI.ComputeSkinType(skin.Id + "#v" + variant);

    private static void Index()
    {
        if (_indexedSkins == SkinAPI.Skins.Count) return;
        _indexedSkins = SkinAPI.Skins.Count;
        _byNumber.Clear();
        foreach (var s in SkinAPI.Skins)
        {
            if (!HasVariants(s)) continue;
            for (int i = 0; i <= s.MaterialVariants.Count; i++) _byNumber[(int)Number(s, i)] = (s, i);
        }
    }

    /// <summary>A variant number → its skin and variant index.</summary>
    public static bool TryDecode(ESkinType t, out CustomSkin skin, out int variant)
    {
        Index();
        if (_byNumber.TryGetValue((int)t, out var v)) { skin = v.skin; variant = v.variant; return true; }
        skin = null; variant = 0;
        return false;
    }

    /// <summary>This machine's current pick for a skin (made on first use).</summary>
    public static int Pick(CustomSkin skin)
    {
        int key = (int)skin.SkinType;
        if (_pick.TryGetValue(key, out int p)) return p;
        var choices = new List<int>();
        if (skin.VariantsIncludeOriginal) choices.Add(0);
        for (int i = 1; i <= skin.MaterialVariants.Count; i++) choices.Add(i);
        if (choices.Count > 1 && _last.TryGetValue(key, out int prev)) choices.Remove(prev);
        p = choices.Count == 0 ? 0 : choices[_rng.Next(choices.Count)];
        _pick[key] = p; _last[key] = p;
        if (Plugin.Cfg.VerboseLogging.Value)
            Plugin.Logger.LogInfo($"{skin}: material variant {(p == 0 ? "original" : skin.MaterialVariants[p - 1].Name)}");
        return p;
    }

    public static void Reroll(CustomSkin skin) { if (skin != null) _pick.Remove((int)skin.SkinType); }
    public static void RerollAll() => _pick.Clear();

    /// <summary>The number to send for a chosen skin: its variant number when it has variants.</summary>
    public static ESkinType ForNetwork(ESkinType chosen)
    {
        if (!Plugin.Cfg.MaterialVariants.Value) return chosen;
        return SkinAPI.TryGetSkin(chosen, out var s) && HasVariants(s) ? Number(s, Pick(s)) : chosen;
    }

    /// <summary>TrySetSkin prefix: turn a variant number into its skin; remember the variant for this body.</summary>
    public static void BeforeSetSkin(CharacterSkinLogic logic, ref ESkinType target)
    {
        _worn.Remove(logic.Pointer);
        if (TryDecode(target, out var skin, out int variant))
        {
            target = skin.SkinType;
            _worn[logic.Pointer] = (logic, skin, variant);
        }
        else if (Plugin.Cfg.MaterialVariants.Value && SkinAPI.TryGetSkin(target, out var s) && HasVariants(s))
            _worn[logic.Pointer] = (logic, s, Pick(s));   // plain skin number (wardrobe preview, older plugin versions)
    }

    /// <summary>TrySetSkin postfix (and the 4 Hz loop): put the body's variant materials on its renderers.</summary>
    public static void Apply(CharacterSkinLogic logic, ESkinType applied)
    {
        if (logic == null || !_worn.TryGetValue(logic.Pointer, out var w)) return;
        if (w.skin.SkinType != applied) { _worn.Remove(logic.Pointer); return; } // fell back to Default (skin not installed)
        Swap(logic, w.skin, w.variant);
    }

    public static void ReapplyAll()
    {
        if (_worn.Count == 0) return;
        List<IntPtr> gone = null;
        foreach (var kv in _worn)
        {
            var l = kv.Value.logic;
            if (l == null || l.WasCollected) { (gone ??= new()).Add(kv.Key); continue; }
            try { Swap(l, kv.Value.skin, kv.Value.variant); } catch { (gone ??= new()).Add(kv.Key); }
        }
        if (gone != null) foreach (var k in gone) _worn.Remove(k);
    }

    public static void Forget(CharacterSkinLogic logic) { if (logic != null) _worn.Remove(logic.Pointer); }

    // material (original or any variant's) -> the skin material name it stands for, per skin
    private static readonly Dictionary<IntPtr, string> _slotOf = new();
    private static readonly Dictionary<(int skin, string slot), Material> _original = new();

    private static void Swap(CharacterSkinLogic logic, CustomSkin skin, int variant)
    {
        var cur = logic.CurrentSkin;
        if (cur == null) return;
        LearnSlots(skin, cur);
        var v = variant > 0 && variant <= skin.MaterialVariants.Count ? skin.MaterialVariants[variant - 1] : null;
        foreach (var kv in cur)
        {
            var list = kv.Value;
            if (list == null) continue;
            for (int i = 0; i < list.Count; i++)
            {
                var r = list[i];
                if (r == null) continue;
                var mats = r.sharedMaterials;
                if (mats == null || mats.Length == 0) continue; // hidden (stump not shown, …)
                bool changed = false;
                var next = new Material[mats.Length];
                for (int m = 0; m < mats.Length; m++)
                {
                    var mat = mats[m];
                    next[m] = mat;
                    if (mat == null || !_slotOf.TryGetValue(mat.Pointer, out var slot)) continue;
                    Material want = null;
                    if (v != null) v.Swaps.TryGetValue(slot, out want);
                    if (want == null) _original.TryGetValue(((int)skin.SkinType, slot), out want);
                    if (want != null && want.Pointer != mat.Pointer) { next[m] = want; changed = true; }
                }
                if (changed) r.sharedMaterials = new Il2CppReferenceArray<Material>(next);
            }
        }
        MaterialStates.Reapply(logic); // keep ghost/dead state on the new materials
    }

    /// <summary>Learn which material stands for which slot the first time a skin is worn (its renderers carry the originals).</summary>
    private static void LearnSlots(CustomSkin skin, Il2CppSystem.Collections.Generic.Dictionary<ESkinBodyPart, Il2CppSystem.Collections.Generic.List<SkinnedMeshRenderer>> cur)
    {
        int key = (int)skin.SkinType;
        foreach (var v in skin.MaterialVariants)
            foreach (var sw in v.Swaps)
                if (sw.Value != null) _slotOf[sw.Value.Pointer] = sw.Key;
        // originals: the skin's own renderers in the bundle (never swapped), by their authored names
        foreach (var list in skin.BodyParts.Values)
            foreach (var r in list)
            {
                if (r == null) continue;
                foreach (var m in r.sharedMaterials)
                {
                    if (m == null || _slotOf.ContainsKey(m.Pointer)) continue;
                    string slot = SlotName(skin, m.name);
                    _slotOf[m.Pointer] = slot;
                    _original[(key, slot)] = m;
                }
            }
    }

    /// <summary>Authored material name (Prepare renames materials to HOS_&lt;number&gt;_&lt;name&gt;).</summary>
    private static string SlotName(CustomSkin skin, string name)
    {
        string prefix = $"HOS_{(int)skin.SkinType}_";
        return name.StartsWith(prefix, StringComparison.Ordinal) ? name.Substring(prefix.Length) : name;
    }
}
