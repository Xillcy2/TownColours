using System.Linq.Expressions;
using System.Reflection;
using Meitou.Data;
using Meitou.Simulation;

/// <summary>
/// Harness calls into the game that gained trailing optional parameters in Meitou 0.22.2-nightly.20261123:
/// GameDatabase.Load(LoadOrder) became Load(LoadOrder, Action&lt;GameDatabase&gt;? edit = null) and World.RunTick(bool publish = true) became
/// RunTick(bool publish = true, bool views = true). A call compiled against the older form is a MissingMethodException on the newer game (and the
/// other way round), so this check, built against the oldest modern game, binds them at run time: whichever form the running game has, any added
/// parameter at its default. On a game with the old form the call is exactly the old one.
/// </summary>
static class GameCalls
{
    static Func<LoadOrder, GameDatabase>? s_load;
    static Action<World>? s_tick;

    /// <summary>GameDatabase.Load(order) on any game.</summary>
    public static GameDatabase LoadDatabase(LoadOrder order) =>
        (s_load ??= Bind<Func<LoadOrder, GameDatabase>>(typeof(GameDatabase), "Load", isStatic: true, typeof(LoadOrder)))(order);

    /// <summary>world.RunTick() on any game (every parameter at its default, as a plain RunTick() call).</summary>
    public static void RunTick(World world) => (s_tick ??= Bind<Action<World>>(typeof(World), "RunTick", isStatic: false))(world);

    /// <summary>
    /// The public method <paramref name="name"/> whose leading parameters are <paramref name="given"/> and every further one optional (the fewest
    /// such parameters first), as a delegate that passes each optional parameter's default.
    /// </summary>
    static T Bind<T>(Type type, string name, bool isStatic, params Type[] given) where T : Delegate
    {
        var flags = BindingFlags.Public | (isStatic ? BindingFlags.Static : BindingFlags.Instance);
        var method = type.GetMethods(flags)
            .Where(m => m.Name == name)
            .Select(m => (Method: m, Parameters: m.GetParameters()))
            .Where(c => c.Parameters.Length >= given.Length
                && c.Parameters.Take(given.Length).Select(p => p.ParameterType).SequenceEqual(given)
                && c.Parameters.Skip(given.Length).All(p => p.IsOptional))
            .OrderBy(c => c.Parameters.Length)
            .Select(c => c.Method)
            .FirstOrDefault() ?? throw new MissingMethodException(type.FullName, name);
        var self = isStatic ? null : Expression.Parameter(type, "self");
        var args = given.Select((t, i) => Expression.Parameter(t, "a" + i)).ToList();
        var parameters = method.GetParameters();
        var call = Expression.Call(self, method, parameters.Select((p, i) => i < given.Length ? (Expression)args[i] : DefaultOf(p)));
        var lambda = self is null ? args : args.Prepend(self).ToList();
        return Expression.Lambda<T>(call, lambda).Compile();
    }

    /// <summary>An optional parameter's default as an expression of the parameter's type (null, or an enum read back as its number, handled).</summary>
    static Expression DefaultOf(ParameterInfo p)
    {
        object? value = p.HasDefaultValue ? p.DefaultValue : null;
        if (value is null || value is DBNull || value == Missing.Value) return Expression.Default(p.ParameterType);
        var type = Nullable.GetUnderlyingType(p.ParameterType) ?? p.ParameterType;
        if (type.IsEnum) value = Enum.ToObject(type, value);
        return Expression.Convert(Expression.Constant(value), p.ParameterType);
    }
}
