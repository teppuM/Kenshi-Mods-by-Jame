using System.Linq.Expressions;
using System.Reflection;

namespace UnintrusiveCharacterTitles;

/// <summary>
/// One earned title entry returned by The Wasteland Remembers (<c>WastelandApi.TitlesOf</c>).
/// </summary>
public sealed record WastelandTitleEntry(string Id, string Name, string Suffix, int Rank, bool IsSquad);

/// <summary>
/// Optional runtime reflection bridge to The Wasteland Remembers (<c>LivingWastelandMeitou.dll</c>).
/// Zero hard dependency: when The Wasteland Remembers is not installed, <see cref="Available"/> is false.
/// Call <see cref="QueryTitles"/> only on the simulation thread (never on the interface thread).
/// </summary>
static class WastelandBridge
{
    const string AssemblyName = "LivingWastelandMeitou";
    const string ApiTypeName = "LivingWasteland.MeitouMod.WastelandApi";
    const int MaxTitlesPerCharacter = 64;

    static int s_checkedAsmCount = -1;
    static bool s_resolved;
    static bool s_loggedError;
    static Func<bool>? s_ready;
    static Func<ulong, IReadOnlyList<IReadOnlyDictionary<string, object>>>? s_titlesOf;
    static Func<string, IReadOnlyList<IReadOnlyDictionary<string, object>>>? s_titlesByName;

    public static bool Available
    {
        get
        {
            EnsureResolved();
            return s_titlesOf is not null || s_titlesByName is not null;
        }
    }

    /// <summary>
    /// True once The Wasteland Remembers is loaded and its world record (<c>WastelandApi.Ready</c>) is initialized.
    /// Zero allocation; safe to call on the simulation thread.
    /// </summary>
    public static bool IsReady
    {
        get
        {
            EnsureResolved();
            if (s_titlesOf is null && s_titlesByName is null) return false;
            if (s_ready is null) return true;
            try
            {
                return s_ready();
            }
            catch
            {
                return false;
            }
        }
    }

    static void EnsureResolved()
    {
        if (Volatile.Read(ref s_resolved)) return;
        var asms = AppDomain.CurrentDomain.GetAssemblies();
        if (asms.Length == Volatile.Read(ref s_checkedAsmCount)) return;

        foreach (var asm in asms)
        {
            if (!string.Equals(asm.GetName().Name, AssemblyName, StringComparison.Ordinal)) continue;
            var apiType = asm.GetType(ApiTypeName);
            if (apiType is null) continue;

            try
            {
                var readyProp = apiType.GetProperty("Ready", BindingFlags.Public | BindingFlags.Static);
                if (readyProp?.PropertyType == typeof(bool) && readyProp.GetMethod is { } readyGetter)
                {
                    s_ready = Expression.Lambda<Func<bool>>(Expression.Property(null, readyGetter)).Compile();
                }

                var titlesOfMethod = apiType.GetMethod("TitlesOf", BindingFlags.Public | BindingFlags.Static, [typeof(ulong)]);
                if (titlesOfMethod is not null
                    && typeof(IReadOnlyList<IReadOnlyDictionary<string, object>>).IsAssignableFrom(titlesOfMethod.ReturnType))
                {
                    var p = Expression.Parameter(typeof(ulong), "lastingId");
                    s_titlesOf = Expression.Lambda<Func<ulong, IReadOnlyList<IReadOnlyDictionary<string, object>>>>(
                        Expression.Convert(Expression.Call(null, titlesOfMethod, p), typeof(IReadOnlyList<IReadOnlyDictionary<string, object>>)), p).Compile();
                }

                var titlesMethod = apiType.GetMethod("Titles", BindingFlags.Public | BindingFlags.Static, [typeof(string)]);
                if (titlesMethod is not null
                    && typeof(IReadOnlyList<IReadOnlyDictionary<string, object>>).IsAssignableFrom(titlesMethod.ReturnType))
                {
                    var p = Expression.Parameter(typeof(string), "character");
                    s_titlesByName = Expression.Lambda<Func<string, IReadOnlyList<IReadOnlyDictionary<string, object>>>>(
                        Expression.Convert(Expression.Call(null, titlesMethod, p), typeof(IReadOnlyList<IReadOnlyDictionary<string, object>>)), p).Compile();
                }
            }
            catch (Exception e)
            {
                LogOnce($"The Wasteland Remembers bridge bind failed ({e.GetBaseException().GetType().Name}: {e.GetBaseException().Message}).");
            }

            Volatile.Write(ref s_resolved, true);
            break;
        }
        Volatile.Write(ref s_checkedAsmCount, asms.Length);
    }

    /// <summary>
    /// Queries a character's earned titles from The Wasteland Remembers, sorted best-first.
    /// Must only be called on the simulation thread.
    /// </summary>
    public static IReadOnlyList<WastelandTitleEntry> QueryTitles(ulong lastingId, string regularName)
    {
        EnsureResolved();
        if (s_titlesOf is null && s_titlesByName is null) return [];
        if (lastingId == 0 && string.IsNullOrEmpty(regularName)) return [];

        try
        {
            if (s_ready is not null && !s_ready()) return [];

            IReadOnlyList<IReadOnlyDictionary<string, object>>? rows = null;
            if (s_titlesOf is not null && lastingId != 0)
                rows = s_titlesOf(lastingId);
            else if (s_titlesByName is not null && !string.IsNullOrEmpty(regularName))
                rows = s_titlesByName(regularName);

            if (rows is null || rows.Count == 0) return [];

            int cap = Math.Min(rows.Count, MaxTitlesPerCharacter);
            var list = new List<WastelandTitleEntry>(cap);
            for (int i = 0; i < cap; i++)
            {
                var row = rows[i];
                if (row is null) continue;

                string id = GetString(row, "Id");
                string name = CleanSingleLine(GetString(row, "Name"));
                if (name.Length == 0) continue;

                string suffix = CleanSingleLine(GetString(row, "Suffix"));
                if (suffix.Length == 0)
                    suffix = FallbackSuffix(name);
                if (suffix.Length > TitleRule.MaxFieldLength)
                    suffix = suffix[..TitleRule.MaxFieldLength];

                bool isSquad = row.TryGetValue("Squad", out var sqObj) && sqObj is true;
                int rank = 4;
                if (row.TryGetValue("Rank", out var rankObj))
                {
                    rank = rankObj switch
                    {
                        int iv => iv,
                        long lv => (int)Math.Clamp(lv, 1, 99),
                        byte bv => bv,
                        _ => 4,
                    };
                }

                list.Add(new WastelandTitleEntry(id, name, suffix, rank, isSquad));
            }
            return list;
        }
        catch (Exception e)
        {
            LogOnce($"The Wasteland Remembers title query failed ({e.GetBaseException().GetType().Name}: {e.GetBaseException().Message}).");
            return [];
        }
    }

    static string GetString(IReadOnlyDictionary<string, object> row, string key) =>
        row.TryGetValue(key, out var v) && v is string s ? s : "";

    static string CleanSingleLine(string value)
    {
        if (string.IsNullOrEmpty(value)) return "";
        string cleaned = value.Replace("\r", "").Replace("\n", "");
        return cleaned.Length <= TitleRule.MaxFieldLength ? cleaned : cleaned[..TitleRule.MaxFieldLength];
    }

    static string FallbackSuffix(string name)
    {
        string trimmed = name.Trim();
        if (trimmed.Length == 0) return "";
        if (trimmed.StartsWith("the ", StringComparison.OrdinalIgnoreCase)
            || trimmed.StartsWith("of ", StringComparison.OrdinalIgnoreCase))
            return " " + trimmed;
        return ", " + trimmed;
    }

    static void LogOnce(string message)
    {
        if (s_loggedError) return;
        s_loggedError = true;
        TitlesMod.Log(message);
    }
}
