using System.Diagnostics;
using System.Numerics;
using System.Reflection;
using System.Runtime.CompilerServices;
using HarmonyLib;
using Meitou.Content;
using Meitou.Data;
using Meitou.Data.World;
using TownColours;
#if MEITOU_MODERN
using PopulationData = Meitou.Simulation.Population.PopulationData;
using WorldObjectRenderer = Meitou.Game.Rendering.Objects.WorldObjectRenderer;
#else
using PopulationData = Meitou.Simulation.PopulationData;
using WorldObjectRenderer = Meitou.Rendering.WorldObjectRenderer;
#endif

// The game folder: MEITOU_GAME_DIR, else the game this check was built against (Directory.Build.props: the layout's GameDir). The Kenshi folder:
// KENSHI_DIR, else the launcher's (launcher.json), else the game's own search.
string meitou = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Meitou");
string? builtFor = Assembly.GetEntryAssembly()?.GetCustomAttributes<AssemblyMetadataAttribute>().FirstOrDefault(a => a.Key == "GameDir")?.Value
    is { Length: > 0 } built && Directory.Exists(built) ? built : null;
string gameDir = Environment.GetEnvironmentVariable("MEITOU_GAME_DIR") is { Length: > 0 } fromEnv ? fromEnv
    : builtFor ?? throw new DirectoryNotFoundException("no game folder: build against one or set MEITOU_GAME_DIR");
Console.WriteLine($"game: {gameDir} ({typeof(TownColoursMod).Assembly.GetName().Name})");
AppDomain.CurrentDomain.AssemblyResolve += (_, e) =>
{
    string f = Path.Combine(gameDir, new AssemblyName(e.Name).Name + ".dll");
    return File.Exists(f) ? Assembly.LoadFrom(f) : null;
};
string command = args.FirstOrDefault() ?? "all";
int failed = 0;
void Check(bool ok, string what) { Console.WriteLine((ok ? "PASS " : "FAIL ") + what); if (!ok) failed++; }

if (command is "hooks" or "all")
{
    // The renderer members found by name, and every Harmony patch applied for real (Harmony refuses a patch whose parameters don't match), then
    // removed: what would otherwise only show in game as "the renderer is not as expected".
    var errors = new List<string>();
    Check(Paint.Find(errors.Add), $"renderer members found (WorldObjectRenderer.Emit, ObjectStreamer.Instance.Placed, Tint) {string.Join("; ", errors)}");
    Check(Paint.OverlayReady, "overlay look: Batch, ObjDraw, BatchFor, PrepareDraws and the renderer's fields found");
    var harmony = new Harmony("towncolours.check");
    try
    {
        Paint.Patch(harmony, errors.Add);
        var patched = harmony.GetPatchedMethods().Select(m => $"{m.DeclaringType?.Name}.{m.Name}").ToList();
        Check(patched.Count == 3 && errors.Count == 0, $"patched: {string.Join(", ", patched)} {string.Join("; ", errors)}");
    }
    catch (Exception e) { Check(false, $"patches: {e.GetBaseException().Message}"); }
    harmony.UnpatchAll("towncolours.check");
    if (failed == 0) Renderer();
}
if (command is "roles" or "all") Roles_();
Console.WriteLine(failed == 0 ? "ALL PASS" : $"{failed} FAILED");
return failed == 0 ? 0 : 1;

// The mod's renderer access on the game's own types (made without their constructors): the tint an object gets, the role a batch is keyed by, and
// the overlay colour its draws take.
void Renderer()
{
    var renderer = typeof(WorldObjectRenderer);
    var instanceType = Paint.Emit!.GetParameters()[0].ParameterType;
    var batchType = renderer.GetNestedType("Batch", BindingFlags.NonPublic)!;
    var drawType = renderer.GetNestedType("ObjDraw", BindingFlags.NonPublic)!;
    object r = RuntimeHelpers.GetUninitializedObject(renderer);

    // Tinted: an outside part of a bar takes the bar's tint; a part of a building with no role keeps its own.
    var bar = new Placed("bar-1", "Bar", "Hub", Vector3.Zero, Role.Bar);
    Paint.Buildings = new Dictionary<string, Placed>(StringComparer.Ordinal) { [bar.Key] = bar };
    Paint.Apply(new Settings());
    object Part(string id)
    {
        object inst = RuntimeHelpers.GetUninitializedObject(instanceType);
        AccessTools.Field(instanceType, "Placed").SetValue(inst, new PlacedMesh("m.mesh", Matrix4x4.Identity, null!, null!, id, PlacedKind.BuildingPart));
        return inst;
    }
    float TintOf(object inst) => (float)AccessTools.Field(instanceType, "Tint").GetValue(inst)!;
    object barPart = Part("bar-1"), homePart = Part("home-1");
    Paint.Prefix(r, barPart); Paint.Postfix();
    Paint.Prefix(r, homePart); Paint.Postfix();
    Check(TintOf(barPart) < 0 && TintOf(homePart) == 0, $"tinted: a bar's part gets a packed tint ({TintOf(barPart)}), a home's keeps none ({TintOf(homePart)})");

    // Overlay: while the bar's part is emitted its role rides in the batch kind; that batch's draws then take the bar's colour, others keep theirs.
    Paint.Apply(new Settings { Look = "overlay", Strength = 1 });
    Paint.Prefix(r, Part("bar-1"));
    int kind = 1;
    Paint.BatchForPrefix(ref kind);
    Paint.Postfix();
    Check(kind == (1 | (int)Role.Bar << 16), $"overlay: the bar's batch kind carries its role ({kind:x})");
    object batch = RuntimeHelpers.GetUninitializedObject(batchType);
    AccessTools.Field(batchType, "Count").SetValue(batch, 1);
    AccessTools.Field(batchType, "Offset").SetValue(batch, 7);
    Paint.BatchForPostfix(kind, batch);
    Check(AccessTools.Field(batchType, "Fading").GetValue(batch) is true, "overlay: the role batch fades as a plain Fading batch does");
    var active = (System.Collections.IList)Activator.CreateInstance(typeof(List<>).MakeGenericType(batchType))!;
    active.Add(batch);
    var draws = Array.CreateInstance(drawType, 4);
    var first = AccessTools.Field(drawType, "FirstInstance");
    for (int i = 0; i < 2; i++) { object d = draws.GetValue(i)!; first.SetValue(d, (uint)(i == 1 ? 7 : 3)); draws.SetValue(d, i); }
    var fields = AccessTools.GetDeclaredFields(renderer);
    FieldInfo Of(Type t, string what) => fields.Single(f => f.FieldType == t && f.Name.TrimStart('_') == what);
    Of(typeof(List<>).MakeGenericType(batchType), "active").SetValue(r, active);
    Of(drawType.MakeArrayType(), "draws").SetValue(r, draws);
    Of(typeof(int), "drawCount").SetValue(r, 2);
    Paint.PrepareDrawsPostfix(r, wire: false);
    var push = AccessTools.Field(drawType, "Push");
    Vector3 Flat(int i) => (Vector3)AccessTools.Field(push.FieldType, "FlatColour").GetValue(push.GetValue(draws.GetValue(i)))!;
    Check(Flat(1) == new Vector3(1f, 0.55f, 0.05f) && Flat(0) == Vector3.Zero, $"overlay: the bar batch's draw is amber ({Flat(1)}), the other draw unchanged ({Flat(0)})");
    Paint.Buildings = null;
}

// The building roles from the real Kenshi data, read as the mod reads them (the game's own rule houses every town's residents).
void Roles_()
{
    var install = KenshiFolder() is { } kenshi ? GameInstall.Open(kenshi)
        : GameInstall.Locate() ?? throw new DirectoryNotFoundException("Kenshi folder not found: set KENSHI_DIR");
    var clock = Stopwatch.StartNew();
    var db = GameCalls.LoadDatabase(LoadOrder.FromInstall(install));
    var levels = WorldLevelData.Load(install, includeInteriors: true);
    var layouts = new BuildingLayouts(db, levels.Interiors);
    ResidentRuins.Apply(db, levels, layouts);
    var byTown = TownBuildings.Build(db, levels, layouts, (x, z) => 0f);
    var data = PopulationData.Create(db, levels.Towns().ToList(), buildings: byTown, roads: levels.Roads(), townZones: levels.TownZones(), level: levels.Level);
    Console.WriteLine($"data: {db.Records.Count} records, {data.Sites.Count} towns, {clock.ElapsedMilliseconds} ms");
    clock.Restart();
    var roles = Roles.Build(data);
    var counts = roles.Values.GroupBy(p => p.Role).OrderByDescending(g => g.Count()).ThenBy(g => g.Key).ToList();
    Console.WriteLine($"{roles.Count} town buildings coloured in {clock.ElapsedMilliseconds} ms: {string.Join(", ", counts.Select(g => $"{g.Key} {g.Count()}"))}");
    Check(roles.Count > 100, "over 100 town buildings have a role");
    foreach (var role in new[] { Role.Bar, Role.Weapons, Role.Armour, Role.General, Role.Barracks, Role.Headquarters })
        Check(roles.Values.Any(p => p.Role == role), $"some buildings are {role}");
    Check(roles.Values.Any(p => p.Town == "The Hub" && p.Role == Role.Bar), "The Hub has a bar");
}

string? KenshiFolder()
{
    if (Environment.GetEnvironmentVariable("KENSHI_DIR") is { Length: > 0 } fromEnv) return fromEnv;
    try
    {
        using var json = System.Text.Json.JsonDocument.Parse(File.ReadAllText(Path.Combine(meitou, "launcher.json")));
        return json.RootElement.TryGetProperty("KenshiPath", out var path) && path.GetString() is { Length: > 0 } p && Directory.Exists(p) ? p : null;
    }
    catch (Exception e) when (e is IOException or System.Text.Json.JsonException) { return null; }
}
