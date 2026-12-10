using System.Numerics;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using System.Text.Json;
using HarmonyLib;
using Meitou.Data.World;
using Meitou.Modding;
using Meitou.Simulation;
#if MEITOU_MODERN
using Meitou.Simulation.Population;
#endif

namespace TownColours;

/// <summary>
/// Town Colours: town buildings take a colour by what they are (bars amber, weapon shops red, armour blue, ...), so a town reads at a glance. Two looks: tinted
/// (the colour multiplies the building's own textures through the renderer's per-object tint, the one farm plants use) or overlay (the strong wash the renderer
/// gives highlighted signs, in the building's colour). Lighting, shadows and detail stay in both. Homes, walls and towers keep their look. Interiors and
/// furniture are never coloured.
/// </summary>
public sealed class TownColoursMod : IMod
{
    internal static ModContext? Context;
    internal static Settings Options = new();

    public void Initialize(ModContext c)
    {
        Context = c;
        Options = Settings.Load(Path.Combine(c.Folder, "TownColours.settings.json"), c);
        if (!Paint.Find(c)) return;
        Paint.Apply(Options);
        Paint.Patch(c.Harmony, c.LogError);
        Rebuild(c.Population, "start");
        // Towns can change (an override after a town falls): every world build reads them again.
        c.AddSystem("town roles", build => { Rebuild(build.Data, "world"); return new Idle(); }, SystemAnchor.End);
        c.AddDebugCommand("Town colours: building at screen centre", ctx => Paint.Describe(ctx.Target));
        c.Log($"ready: {Options.Describe()}");
    }

    static void Rebuild(PopulationData data, string when) => Task.Run(() =>
    {
        try
        {
            var watch = System.Diagnostics.Stopwatch.StartNew();
            var roles = Roles.Build(data);
            Paint.Buildings = roles;
            string counts = string.Join(", ", roles.Values.GroupBy(p => p.Role).OrderByDescending(g => g.Count()).Select(g => $"{g.Key} {g.Count()}"));
            Context?.Log($"{roles.Count} town buildings coloured ({when}, {watch.ElapsedMilliseconds} ms): {counts}");
        }
        catch (Exception e) { Context?.LogError($"building roles not read ({e.GetBaseException().Message}); no colours"); }
    });

    /// <summary>Does nothing each tick; it exists so the mod hears when a world is built.</summary>
    sealed class Idle : ITickSystem { }
}

/// <summary>The palette: a named colour per role, how strong, and whether signs take it too.</summary>
public sealed class Settings
{
    public bool Enabled { get; set; } = true;
    /// <summary>"tint": the colour mixed into the textures. "overlay": the strong wash highlighted signs get.</summary>
    public string Look { get; set; } = "tint";
    public double Strength { get; set; } = 0.7;
    public bool Signs { get; set; } = true;
    public string Bar { get; set; } = "amber";
    public string Weapons { get; set; } = "red";
    public string Armour { get; set; } = "blue";
    public string General { get; set; } = "yellow";
    public string Food { get; set; } = "green";
    public string Robotics { get; set; } = "teal";
    public string Medical { get; set; } = "white";
    public string Books { get; set; } = "purple";
    public string Headquarters { get; set; } = "gold";
    public string Barracks { get; set; } = "slate";
    public string Drugs { get; set; } = "pink";

    internal string ColourOf(Role role) => role switch
    {
        Role.Bar => Bar, Role.Weapons => Weapons, Role.Armour => Armour, Role.General => General, Role.Food => Food, Role.Robotics => Robotics,
        Role.Medical => Medical, Role.Books => Books, Role.Headquarters => Headquarters, Role.Barracks => Barracks, Role.Drugs => Drugs, _ => "off",
    };

    internal bool Overlay => string.Equals(Look, "overlay", StringComparison.OrdinalIgnoreCase);

    internal string Describe() => !Enabled ? "off" : $"{(Overlay ? "overlay" : "tinted")}, strength {Strength:0.##}, signs {(Signs ? "on" : "off")}";

    static readonly JsonSerializerOptions Json = new() { PropertyNameCaseInsensitive = true, ReadCommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true };

    internal static Settings Load(string path, ModContext c)
    {
        try
        {
            if (File.Exists(path)) return JsonSerializer.Deserialize<Settings>(File.ReadAllText(path), Json) ?? new();
        }
        catch (Exception e) { c.LogError($"settings file unreadable, using defaults: {e.Message}"); }
        return new();
    }

    internal static bool TryParse(string json, out Settings settings)
    {
        try { settings = JsonSerializer.Deserialize<Settings>(json, Json) ?? new(); return true; }
        catch { settings = new(); return false; }
    }
}

/// <summary>
/// The renderer side. A prefix on <c>WorldObjectRenderer.Emit</c> (each drawn object, each frame) sets the object's tint when it is an outside part (or a sign) of a
/// coloured town building. The tint is the renderer's own: <c>ObjectStreamer.Instance.Tint</c>, packed as <c>WorldObjectRenderer.PackTint</c> packs it, which the
/// object shader multiplies the albedo by.
/// </summary>
static class Paint
{
    internal static MethodInfo? Emit;
    static AccessTools.FieldRef<object, PlacedMesh>? placed;
    static AccessTools.FieldRef<object, float>? tint;

    /// <summary>The town buildings with a role, by key; replaced whole when towns are read again.</summary>
    internal static volatile Dictionary<string, Placed>? Buildings;

    /// <summary>The packed tint per role (0 = none); replaced whole when the settings change.</summary>
    static volatile float[] packed = new float[Enum.GetValues<Role>().Length];
    /// <summary>The overlay colour per role (zero = none), when the overlay look is chosen; null in the tinted look.</summary>
    static volatile Vector3[]? overlay;
    static volatile bool signs = true;

    // The overlay look. The renderer draws a batch of instances with one flat colour (FlatColour, the shader's highlight wash); a batch is keyed by
    // (mesh, materials, level, kind). While a coloured building's part is emitted, its role rides in the kind's high bits, so each role gets its own
    // batches; after the draw list is built, those batches' draws take the role's colour.
    internal static MethodInfo? BatchFor, PrepareDraws;
    internal static bool OverlayReady;
    const int RoleShift = 16, KindMask = 0xFFFF, NoOverlayKinds = 8 | 16 | 32 | 64;   // ghost and highlight batches keep their own colour
    [ThreadStatic] static int emitting;
    static AccessTools.FieldRef<object, bool>? depthPass, batchFading;
    static AccessTools.FieldRef<object, int>? batchCount, batchOffset, drawCount;
    static AccessTools.FieldRef<object, System.Collections.IList>? active;
    static AccessTools.FieldRef<object, Array>? draws;
    static Func<Array, int, uint>? firstInstance;
    static Action<Array, int, Vector3>? setFlatColour;
    static readonly ConditionalWeakTable<object, StrongBox<int>> batchRole = new();
    static long nextLiveCheck;

    /// <summary>The colours a role can take, as albedo multipliers (each channel up to 1.275, the renderer's tint range).</summary>
    static readonly Dictionary<string, Vector3> Palette = new(StringComparer.OrdinalIgnoreCase)
    {
        ["amber"] = new(1.25f, 0.92f, 0.5f), ["red"] = new(1.25f, 0.55f, 0.45f), ["blue"] = new(0.6f, 0.8f, 1.25f), ["green"] = new(0.7f, 1.2f, 0.55f),
        ["yellow"] = new(1.2f, 1.12f, 0.55f), ["teal"] = new(0.5f, 1.12f, 1.15f), ["white"] = new(1.25f, 1.22f, 1.15f), ["purple"] = new(1.0f, 0.62f, 1.25f),
        ["gold"] = new(1.25f, 1.05f, 0.4f), ["slate"] = new(0.78f, 0.85f, 1.0f), ["pink"] = new(1.25f, 0.7f, 0.95f), ["orange"] = new(1.25f, 0.75f, 0.4f),
    };

    internal static bool Find(ModContext c) => Find(c.LogError);

    /// <summary>Finds the renderer's members (also run by the offline check, TownColoursCheck); false when the mod cannot run.</summary>
    internal static bool Find(Action<string> logError)
    {
#if MEITOU_MODERN
        var renderer = typeof(Meitou.Game.Rendering.Objects.WorldObjectRenderer);
        var instance = renderer.Assembly.GetType("Meitou.Game.Rendering.Objects.ObjectStreamer+Instance");
#else
        var renderer = typeof(Meitou.Rendering.WorldObjectRenderer);
        var instance = renderer.Assembly.GetType("Meitou.Rendering.ObjectStreamer+Instance");
#endif
        Emit = renderer.GetMethods(BindingFlags.Instance | BindingFlags.NonPublic)
            .FirstOrDefault(m => m.Name == "Emit" && m.GetParameters() is { Length: 5 } p && p[0].ParameterType == instance && p[0].Name == "inst");
        var placedField = instance is null ? null : AccessTools.Field(instance, "Placed");
        var tintField = instance is null ? null : AccessTools.Field(instance, "Tint");
        if (Emit is null || placedField?.FieldType != typeof(PlacedMesh) || tintField?.FieldType != typeof(float))
        {
            logError("the renderer is not as expected (WorldObjectRenderer.Emit / ObjectStreamer.Instance.Placed, Tint); mod off");
            return false;
        }
        placed = AccessTools.FieldRefAccess<PlacedMesh>(instance, "Placed");
        tint = AccessTools.FieldRefAccess<float>(instance, "Tint");
        try { OverlayReady = FindOverlay(renderer); } catch (Exception e) { logError($"overlay look: {e.Message}"); }
        return true;
    }

    /// <summary>The patches, after <see cref="Find(Action{string})"/> found the members (also applied by the offline check).</summary>
    internal static void Patch(Harmony h, Action<string> logError)
    {
        h.Patch(Emit!, prefix: new HarmonyMethod(typeof(Paint), nameof(Prefix)), postfix: new HarmonyMethod(typeof(Paint), nameof(Postfix)));
        if (OverlayReady)
        {
            h.Patch(BatchFor!, prefix: new HarmonyMethod(typeof(Paint), nameof(BatchForPrefix)), postfix: new HarmonyMethod(typeof(Paint), nameof(BatchForPostfix)));
            h.Patch(PrepareDraws!, postfix: new HarmonyMethod(typeof(Paint), nameof(PrepareDrawsPostfix)));
        }
        else logError("the renderer's batches are not as expected; the overlay look is not available (the tinted look still works)");
    }

#if MEITOU_MODERN
    // From 0.17.2 the renderer's private fields are _camelCase (the game's naming pass).
    const string DepthPassField = "_depthPass", DrawCountField = "_drawCount", ActiveField = "_active", DrawsField = "_draws";
#else
    const string DepthPassField = "depthPass", DrawCountField = "drawCount", ActiveField = "active", DrawsField = "draws";
#endif

    static bool FindOverlay(Type renderer)
    {
        var batch = renderer.GetNestedType("Batch", BindingFlags.NonPublic);
        var draw = renderer.GetNestedType("ObjDraw", BindingFlags.NonPublic);
        BatchFor = AccessTools.Method(renderer, "BatchFor");
        PrepareDraws = AccessTools.Method(renderer, "PrepareDraws");
        if (batch is null || draw is null || BatchFor is null || PrepareDraws is null) return false;
        if (BatchFor.GetParameters() is not { Length: 4 } p || p[3].Name != "kind" || p[3].ParameterType != typeof(int) || BatchFor.ReturnType != batch) return false;
        var push = AccessTools.Field(draw, "Push");
        var flat = push is null ? null : AccessTools.Field(push.FieldType, "FlatColour");
        var first = AccessTools.Field(draw, "FirstInstance");
        if (flat?.FieldType != typeof(Vector3) || first?.FieldType != typeof(uint)) return false;
        if (AccessTools.Field(renderer, DrawsField)?.FieldType != draw.MakeArrayType() || AccessTools.Field(renderer, ActiveField) is null) return false;
        depthPass = AccessTools.FieldRefAccess<bool>(renderer, DepthPassField);
        drawCount = AccessTools.FieldRefAccess<int>(renderer, DrawCountField);
        active = AccessTools.FieldRefAccess<System.Collections.IList>(renderer, ActiveField);
        draws = AccessTools.FieldRefAccess<Array>(renderer, DrawsField);
        batchFading = AccessTools.FieldRefAccess<bool>(batch, "Fading");
        batchCount = AccessTools.FieldRefAccess<int>(batch, "Count");
        batchOffset = AccessTools.FieldRefAccess<int>(batch, "Offset");

        // draws[i].FirstInstance and draws[i].Push.FlatColour = c, in place (the draws are structs in an array).
        var get = new DynamicMethod("TownColours.FirstInstance", typeof(uint), [typeof(Array), typeof(int)], renderer, true);
        var il = get.GetILGenerator();
        il.Emit(OpCodes.Ldarg_0); il.Emit(OpCodes.Castclass, draw.MakeArrayType()); il.Emit(OpCodes.Ldarg_1); il.Emit(OpCodes.Ldelema, draw);
        il.Emit(OpCodes.Ldfld, first); il.Emit(OpCodes.Ret);
        firstInstance = get.CreateDelegate<Func<Array, int, uint>>();
        var set = new DynamicMethod("TownColours.SetFlatColour", null, [typeof(Array), typeof(int), typeof(Vector3)], renderer, true);
        il = set.GetILGenerator();
        il.Emit(OpCodes.Ldarg_0); il.Emit(OpCodes.Castclass, draw.MakeArrayType()); il.Emit(OpCodes.Ldarg_1); il.Emit(OpCodes.Ldelema, draw);
        il.Emit(OpCodes.Ldflda, push!); il.Emit(OpCodes.Ldarg_2); il.Emit(OpCodes.Stfld, flat); il.Emit(OpCodes.Ret);
        setFlatColour = set.CreateDelegate<Action<Array, int, Vector3>>();
        return true;
    }

    /// <summary>The settings as packed tints: each role's colour mixed with white by the strength.</summary>
    internal static void Apply(Settings s)
    {
        var next = new float[packed.Length];
        Vector3[]? wash = null;
        float k = (float)Math.Clamp(s.Strength, 0, 1);
        if (s.Enabled && s.Overlay && OverlayReady && k > 0)
        {
            // The shader's wash: mix(colour, colour * F * 1.6 + F * 0.12, 0.7). F near 0.6 grey leaves a colour about as it is, so strength moves F from there.
            wash = new Vector3[packed.Length];
            foreach (var role in Enum.GetValues<Role>())
                if (role != Role.None && Vivid.TryGetValue(s.ColourOf(role), out var colour))
                    wash[(int)role] = Vector3.Lerp(new Vector3(0.6f), colour, k);
        }
        else if (s.Enabled)
        {
            foreach (var role in Enum.GetValues<Role>())
                if (role != Role.None && Palette.TryGetValue(s.ColourOf(role), out var colour))
                    next[(int)role] = Pack(Vector3.Lerp(Vector3.One, colour, k));
        }
        signs = s.Signs;
        packed = next;
        overlay = wash;
    }

    /// <summary>The overlay look's colours: full colours, as the sign highlight's yellow is.</summary>
    static readonly Dictionary<string, Vector3> Vivid = new(StringComparer.OrdinalIgnoreCase)
    {
        ["amber"] = new(1f, 0.55f, 0.05f), ["red"] = new(1f, 0.12f, 0.08f), ["blue"] = new(0.15f, 0.4f, 1f), ["green"] = new(0.25f, 1f, 0.15f),
        ["yellow"] = new(1f, 1f, 0f), ["teal"] = new(0f, 0.9f, 0.9f), ["white"] = new(1f, 1f, 1f), ["purple"] = new(0.7f, 0.2f, 1f),
        ["gold"] = new(1f, 0.8f, 0f), ["slate"] = new(0.45f, 0.55f, 0.75f), ["pink"] = new(1f, 0.3f, 0.7f), ["orange"] = new(1f, 0.45f, 0f),
    };

    /// <summary>The renderer's tint packing: each channel in [0, 1.275] to 8 bits, r + 256 g + 65536 b, stored as -(packed + 1).</summary>
    static float Pack(Vector3 c)
    {
        static int Q(float v) => (int)MathF.Round(Math.Clamp(v / 1.275f, 0, 1) * 255);
        return -(Q(c.X) + 256 * Q(c.Y) + 65536 * Q(c.Z) + 1);
    }

    /// <summary>Before an object is drawn: the tint of its building's role (or none), on outside parts and, when chosen, signs.</summary>
    public static void Prefix(object __instance, object inst)
    {
        emitting = 0;
        try
        {
            CheckLive();
            if (Buildings is not { } map) return;
            var p = placed!(inst);
            if (p.Kind != PlacedKind.BuildingPart || p.Interior) return;
            string key;
            if (p.ParentPlacementId is { } parent)
            {
                if (!signs || !p.Owner.GetBool("is sign")) return;   // furniture and other layout objects keep their look
                key = parent;
            }
            else key = p.PlacementId;
            if (!map.TryGetValue(key, out var building)) return;
            tint!(inst) = packed[(int)building.Role];
            if (overlay is { } wash && wash[(int)building.Role] != Vector3.Zero && !depthPass!(__instance)) emitting = (int)building.Role;
        }
        catch { }   // never break the frame
    }

    public static void Postfix() => emitting = 0;

    /// <summary>While a coloured part is emitted: its role into the batch kind's high bits, so the role's parts batch apart.</summary>
    public static void BatchForPrefix(ref int kind)
    {
        if (emitting != 0 && (kind & NoOverlayKinds) == 0) kind |= emitting << RoleShift;
    }

    /// <summary>A role batch: Fading as the plain kind gives it, and its role kept for the draws.</summary>
    public static void BatchForPostfix(int kind, object __result)
    {
        int role = kind >> RoleShift;
        if (role == 0 || __result is null) return;
        try
        {
            const int flags = 4 | 8 | 16 | 32 | 64 | 128;
            batchFading!(__result) = ((kind & KindMask) & ~flags) != 0;
            if (!batchRole.TryGetValue(__result, out _)) batchRole.AddOrUpdate(__result, new StrongBox<int>(role));
        }
        catch { }
    }

    /// <summary>After the draw list is built: each role batch's draws take the role's colour (not in a shadow pass or the wireframe view).</summary>
    public static void PrepareDrawsPostfix(object __instance, bool wire)
    {
        try
        {
            if (overlay is not { } wash || wire || depthPass!(__instance)) return;
            Dictionary<uint, Vector3>? byOffset = null;
            foreach (var b in active!(__instance))
                if (batchCount!(b) > 0 && batchRole.TryGetValue(b, out var role) && role.Value < wash.Length && wash[role.Value] != Vector3.Zero)
                    (byOffset ??= [])[(uint)batchOffset!(b)] = wash[role.Value];
            if (byOffset is null) return;
            var list = draws!(__instance);
            int n = drawCount!(__instance);
            for (int i = 0; i < n; i++)
                if (byOffset.TryGetValue(firstInstance!(list, i), out var colour)) setFlatColour!(list, i, colour);
        }
        catch { }   // never break the frame
    }

    /// <summary>Twice a second at most: new values from the Mod Settings window.</summary>
    static void CheckLive()
    {
        long now = Environment.TickCount64;
        long due = Interlocked.Read(ref nextLiveCheck);
        if (now < due || Interlocked.CompareExchange(ref nextLiveCheck, now + 500, due) != due) return;
        if (TownColoursMod.Context is not { } c || LiveSettings.Changed(c.Name) is not { } json) return;
        if (!Settings.TryParse(json, out var next)) return;
        bool changed = next.Describe() != TownColoursMod.Options.Describe()
            || Enum.GetValues<Role>().Any(r => next.ColourOf(r) != TownColoursMod.Options.ColourOf(r));
        TownColoursMod.Options = next;
        Apply(next);
        if (changed) c.Log($"settings changed: {next.Describe()}");
    }

    /// <summary>For the F10 row: the coloured building nearest the camera target.</summary>
    internal static string Describe(Vector3 target)
    {
        if (Buildings is not { } map) return "Town colours: towns not read yet";
        Placed? best = null;
        float bestD = float.MaxValue;
        foreach (var b in map.Values)
        {
            float d = Vector2.Distance(new(b.Position.X, b.Position.Z), new(target.X, target.Z));
            if (d < bestD) (best, bestD) = (b, d);
        }
        if (best is null || bestD > 1500) return $"Town colours: no coloured building near the screen centre ({map.Count} in all)";
        return $"Town colours: {best.Name} in {best.Town}: {best.Role} ({TownColoursMod.Options.ColourOf(best.Role)})";
    }
}
