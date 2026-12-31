using System.Text.Json;
using System.Text.RegularExpressions;
using JobRadar.Core.Locations;
using JobRadar.Core.Ranking;
using JobRadar.Core.Salary;
using JobRadar.Core.Screening;
using JobRadar.Core.Titles;

namespace JobRadar.Core.Profiles;

public static class ProfileLoader
{
    private static readonly TimeSpan RegexTimeout = TimeSpan.FromMilliseconds(100);

    public static Profile Load(string json)
    {
        JsonDocument doc;
        try
        {
            doc = JsonDocument.Parse(json);
        }
        catch (JsonException ex)
        {
            throw new ProfileValidationException(new[]
            {
                $"$: malformed JSON (line {(ex.LineNumber ?? 0) + 1}, position {(ex.BytePositionInLine ?? 0) + 1}): {ex.Message}"
            });
        }

        using (doc)
        {
            var errors = new List<string>();
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                throw new ProfileValidationException(new[] { "$: expected an object" });
            }

            var salary = ReadSalary(root, errors);
            var titles = ReadTitles(root, errors);
            var hardware = ReadStringList(root, "hardwareCompanies", "$.hardwareCompanies", errors);
            var ingest = ReadIngest(root, errors);
            var remote = ReadRemote(root, errors);
            var metro = ReadMetro(root, errors);
            var freshness = ReadFreshness(root, errors);
            var roles = ReadRoles(root, errors);
            var prune = ReadPrune(root, errors);
            var rules = ReadRules(root, prune, errors);
            var stack = ReadStack(root, errors);
            var rank = ReadRank(root, errors);
            // Without a metro place every onsite job would be outside the metro.
            if (prune is not null && metro is not null && metro.Places.Count == 0 && prune.Rules.Contains(PruneRules.Location, StringComparer.Ordinal))
                errors.Add("$.prune.rules: the location rule needs metro.places");

            if (errors.Count > 0)
            {
                throw new ProfileValidationException(errors);
            }
            return new Profile(salary!, titles!, hardware!, ingest!, remote!, metro!) { Freshness = freshness!, Roles = roles!, Rules = rules!, Stack = stack!, Prune = prune!, Rank = rank! };
        }
    }

    private static SalaryRules? ReadSalary(JsonElement root, List<string> errors)
    {
        if (!TryObject(root, "salary", "$.salary", errors, out var s)) return null;
        var floor = ReadNumber(s, "floorUsd", "$.salary.floorUsd", errors);
        var ceiling = ReadNumber(s, "ceilingUsd", "$.salary.ceilingUsd", errors);
        if (floor is null || ceiling is null) return null;
        if (floor <= 0) errors.Add("$.salary.floorUsd: must be greater than 0");
        if (ceiling <= 0) errors.Add("$.salary.ceilingUsd: must be greater than 0");
        if (floor > 0 && ceiling > 0 && floor >= ceiling)
            errors.Add("$.salary.floorUsd: must be less than ceilingUsd");
        var maxBottom = ReadMaxBottom(s, floor.Value, errors);
        var removeNonUsd = false;
        if (s.TryGetProperty("removeNonUsd", out var nonUsd) && nonUsd.ValueKind != JsonValueKind.Null)
        {
            if (nonUsd.ValueKind is JsonValueKind.True or JsonValueKind.False) removeNonUsd = nonUsd.GetBoolean();
            else errors.Add("$.salary.removeNonUsd: expected true, false or null");
        }
        return new SalaryRules(floor.Value, ceiling.Value) { MaxBottomUsd = maxBottom, RemoveNonUsd = removeNonUsd };
    }

    /// <summary>Optional <c>salary.maxBottomUsd</c>: absent or null turns the check off.</summary>
    private static double? ReadMaxBottom(JsonElement s, double floor, List<string> errors)
    {
        const string path = "$.salary.maxBottomUsd";
        if (!s.TryGetProperty("maxBottomUsd", out var v) || v.ValueKind == JsonValueKind.Null) return null;
        if (v.ValueKind != JsonValueKind.Number) { errors.Add($"{path}: expected a number or null"); return null; }
        var value = v.GetDouble();
        if (value <= floor) { errors.Add($"{path}: must be greater than floorUsd"); return null; }
        return value;
    }

    private static TitleRuleSet? ReadTitles(JsonElement root, List<string> errors)
    {
        if (!TryObject(root, "titles", "$.titles", errors, out var t)) return null;

        var removals = new List<TitleRemovalRule>();
        if (!t.TryGetProperty("removals", out var arr))
            errors.Add("$.titles.removals: required field is missing");
        else if (arr.ValueKind != JsonValueKind.Array)
            errors.Add("$.titles.removals: expected an array");
        else
        {
            var i = 0;
            foreach (var item in arr.EnumerateArray())
            {
                var path = $"$.titles.removals[{i++}]";
                if (item.ValueKind != JsonValueKind.Object)
                {
                    errors.Add($"{path}: expected an object");
                    continue;
                }
                var category = ReadNonEmptyString(item, "category", path + ".category", errors);
                var pattern = ReadNonEmptyString(item, "pattern", path + ".pattern", errors);
                if (pattern is not null) CheckRegex(pattern, path + ".pattern", errors);
                var rescue = ReadStringList(item, "rescueTokens", path + ".rescueTokens", errors);
                if (category is not null && pattern is not null && rescue is not null)
                    removals.Add(new TitleRemovalRule(category, pattern, rescue));
            }
        }

        var keep = ReadStringList(t, "keepPatterns", "$.titles.keepPatterns", errors);
        if (keep is not null)
        {
            for (var i = 0; i < keep.Count; i++) CheckRegex(keep[i], $"$.titles.keepPatterns[{i}]", errors);
        }
        return keep is null ? null : new TitleRuleSet(removals, keep);
    }

    private static IngestSettings? ReadIngest(JsonElement root, List<string> errors)
    {
        if (!TryObject(root, "ingest", "$.ingest", errors, out var i)) return null;
        var sources = ReadNonEmptyStringList(i, "sources", "$.ingest.sources", errors);
        if (sources is not null)
        {
            for (var k = 0; k < sources.Count; k++)
            {
                if (!KnownSources.Contains(sources[k]))
                {
                    errors.Add($"$.ingest.sources[{k}]: unknown source '{sources[k]}' (expected one of {string.Join(", ", KnownSources)})");
                    sources = null;
                    break;
                }
            }
        }
        var terms = ReadNonEmptyStringList(i, "titleTerms", "$.ingest.titleTerms", errors);
        return sources is null || terms is null ? null : new IngestSettings(sources, terms);
    }

    private static RemoteLexicon? ReadRemote(JsonElement root, List<string> errors)
    {
        if (!TryObject(root, "remote", "$.remote", errors, out var r)) return null;
        var location = ReadNonEmptyStringList(r, "locationTerms", "$.remote.locationTerms", errors);
        var phrases = ReadNonEmptyStringList(r, "descriptionPhrases", "$.remote.descriptionPhrases", errors);
        if (phrases is not null)
        {
            for (var k = 0; k < phrases.Count; k++)
            {
                // A bare word ("remote", "distributed") must never count in a description.
                if (!MultiWord.IsMatch(phrases[k].Trim()))
                {
                    errors.Add($"$.remote.descriptionPhrases[{k}]: must be a multi-word phrase");
                    phrases = null;
                    break;
                }
            }
        }
        var hybrid = ReadOptionalBool(r, "hybridCountsOnlyInMetro", "$.remote.hybridCountsOnlyInMetro", true, errors);
        var generic = ReadOptionalBool(r, "descriptionPhrasesNeedGenericLocation", "$.remote.descriptionPhrasesNeedGenericLocation", true, errors);
        return location is null || phrases is null ? null : new RemoteLexicon(location, phrases, hybrid, generic);
    }

    private static bool ReadOptionalBool(JsonElement obj, string name, string path, bool fallback, List<string> errors)
    {
        if (!obj.TryGetProperty(name, out var v)) return fallback;
        if (v.ValueKind is JsonValueKind.True or JsonValueKind.False) return v.GetBoolean();
        errors.Add($"{path}: expected true or false");
        return fallback;
    }

    /// <summary>The optional <c>freshness</c> section. Absent means <see cref="FreshnessSettings.Default"/>.</summary>
    private static FreshnessSettings? ReadFreshness(JsonElement root, List<string> errors)
    {
        if (!root.TryGetProperty("freshness", out _)) return FreshnessSettings.Default;
        if (!TryObject(root, "freshness", "$.freshness", errors, out var f)) return null;
        const string path = "$.freshness.maxPostingAgeDays";
        if (!f.TryGetProperty("maxPostingAgeDays", out var v)) { errors.Add($"{path}: required field is missing"); return null; }
        if (v.ValueKind != JsonValueKind.Number || !v.TryGetInt32(out var days))
        {
            errors.Add($"{path}: expected a whole number of days");
            return null;
        }
        if (days < 1 || days > FreshnessSettings.MaxAllowedDays)
        {
            errors.Add($"{path}: must be between 1 and {FreshnessSettings.MaxAllowedDays}");
            return null;
        }
        return new FreshnessSettings(days);
    }

    /// <summary>The optional <c>roles</c> section. Absent means <see cref="RoleSettings.Default"/>.</summary>
    private static RoleSettings? ReadRoles(JsonElement root, List<string> errors)
    {
        if (!root.TryGetProperty("roles", out _)) return RoleSettings.Default;
        if (!TryObject(root, "roles", "$.roles", errors, out var r)) return null;
        var list = ReadStringList(r, "removeFamilies", "$.roles.removeFamilies", errors);
        if (list is null) return null;
        var ok = true;
        for (var k = 0; k < list.Count; k++)
        {
            if (RoleFamilies.All.Contains(list[k])) continue;
            errors.Add($"$.roles.removeFamilies[{k}]: unknown role family '{list[k]}'; known: {string.Join(", ", RoleFamilies.All)}");
            ok = false;
        }
        return ok ? new RoleSettings(list) : null;
    }

    /// <summary>The optional <c>rules</c> section. Absent means every AI rule in shadow.</summary>
    private static RuleSwitches? ReadRules(JsonElement root, PruneSettings? prune, List<string> errors)
    {
        if (!root.TryGetProperty("rules", out _)) return RuleSwitches.Default;
        if (!TryObject(root, "rules", "$.rules", errors, out var r)) return null;
        var list = ReadStringList(r, "enabled", "$.rules.enabled", errors);
        if (list is null) return null;
        var ok = true;
        for (var k = 0; k < list.Count; k++)
        {
            if (!AiRules.All.Contains(list[k]))
            {
                errors.Add($"$.rules.enabled[{k}]: unknown rule '{list[k]}'; known: {string.Join(", ", AiRules.All)}");
                ok = false;
            }
            else if (prune is not null && list[k] != "role" && !prune.Rules.Contains(list[k], StringComparer.Ordinal))
            {
                errors.Add($"$.rules.enabled[{k}]: the {list[k]} rule is not active; add it to prune.rules first");
                ok = false;
            }
        }
        return ok ? new RuleSwitches(new HashSet<string>(list, StringComparer.Ordinal)) : null;
    }

    /// <summary>
    /// The optional <c>rank</c> section with optional <c>weights</c>: whole numbers keyed by <see cref="RankWeights.Keys"/>.
    /// Absent means every weight at its default; a missing key takes its default; an unknown key or a value that is not a
    /// whole number is an error.
    /// </summary>
    private static RankSettings? ReadRank(JsonElement root, List<string> errors)
    {
        if (!root.TryGetProperty("rank", out _)) return RankSettings.Default;
        if (!TryObject(root, "rank", "$.rank", errors, out var r)) return null;
        var weights = RankWeights.Default;
        var ok = true;
        var pay = ReadRankPay(r, errors);
        if (pay is null) ok = false;
        if (!r.TryGetProperty("weights", out var w)) return ok ? new RankSettings(weights) { Pay = pay! } : null;
        if (w.ValueKind != JsonValueKind.Object) { errors.Add("$.rank.weights: expected an object"); return null; }
        foreach (var p in w.EnumerateObject())
        {
            var path = $"$.rank.weights.{p.Name}";
            if (!RankWeights.IsKey(p.Name))
            {
                errors.Add($"{path}: unknown weight '{p.Name}' in rank.weights; known: {string.Join(", ", RankWeights.Keys)}");
                ok = false;
            }
            else if (p.Value.ValueKind != JsonValueKind.Number || !p.Value.TryGetInt32(out var value))
            {
                errors.Add($"{path}: expected a whole number");
                ok = false;
            }
            else weights = weights.With(p.Name, value);
        }
        return ok ? new RankSettings(weights) { Pay = pay! } : null;
    }

    /// <summary>The optional <c>rank.pay</c> object: <c>lowTopUsd</c> and <c>highBottomUsd</c>, each a positive whole number.</summary>
    private static RankPay? ReadRankPay(JsonElement rank, List<string> errors)
    {
        if (!rank.TryGetProperty("pay", out var pay)) return RankPay.None;
        if (pay.ValueKind != JsonValueKind.Object) { errors.Add("$.rank.pay: expected an object"); return null; }
        int? low = null, high = null;
        var ok = true;
        foreach (var p in pay.EnumerateObject())
        {
            var path = $"$.rank.pay.{p.Name}";
            if (p.Name is not ("lowTopUsd" or "highBottomUsd"))
            {
                errors.Add($"{path}: unknown key '{p.Name}' in rank.pay; known: lowTopUsd, highBottomUsd");
                ok = false;
            }
            else if (p.Value.ValueKind != JsonValueKind.Number || !p.Value.TryGetInt32(out var value) || value <= 0)
            {
                errors.Add($"{path}: expected a positive whole number");
                ok = false;
            }
            else if (p.Name == "lowTopUsd") low = value;
            else high = value;
        }
        return ok ? new RankPay(low, high) : null;
    }

    /// <summary>The optional <c>stack</c> section. Absent means no items. Names are unique ignoring case.</summary>
    private static StackSettings? ReadStack(JsonElement root, List<string> errors)
    {
        if (!root.TryGetProperty("stack", out _)) return StackSettings.Default;
        if (!TryObject(root, "stack", "$.stack", errors, out var s)) return null;
        if (!s.TryGetProperty("items", out var arr)) { errors.Add("$.stack.items: required field is missing"); return null; }
        if (arr.ValueKind != JsonValueKind.Array) { errors.Add("$.stack.items: expected an array"); return null; }

        var items = new List<StackItem>();
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var taken = new HashSet<string>(StringComparer.OrdinalIgnoreCase); // every name and alias so far
        var ok = true;
        var k = 0;
        foreach (var item in arr.EnumerateArray())
        {
            var path = $"$.stack.items[{k++}]";
            if (item.ValueKind != JsonValueKind.Object) { errors.Add($"{path}: expected an object"); ok = false; continue; }
            var name = ReadNonEmptyString(item, "name", path + ".name", errors)?.Trim();
            var aliases = ReadStringList(item, "aliases", path + ".aliases", errors);
            if (aliases is not null)
            {
                for (var a = 0; a < aliases.Count; a++)
                {
                    if (!string.IsNullOrWhiteSpace(aliases[a])) { aliases[a] = aliases[a].Trim(); continue; }
                    errors.Add($"{path}.aliases[{a}]: expected a non-empty string");
                    aliases = null;
                    break;
                }
            }
            if (name is not null && !names.Add(name))
            {
                errors.Add($"{path}.name: duplicate stack name '{name}'");
                name = null;
            }
            else if (name is not null && !taken.Add(name))
            {
                errors.Add($"{path}.name: '{name}' repeats another stack item's alias");
                name = null;
            }
            if (name is not null && aliases is not null)
            {
                for (var a = 0; a < aliases.Count; a++)
                {
                    if (string.Equals(aliases[a], name, StringComparison.OrdinalIgnoreCase)) continue;
                    if (taken.Add(aliases[a])) continue;
                    errors.Add($"{path}.aliases[{a}]: '{aliases[a]}' repeats another stack name or alias");
                    aliases = null;
                    break;
                }
            }
            string? group = null;
            if (item.TryGetProperty("group", out var g))
            {
                if (g.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(g.GetString()))
                {
                    errors.Add($"{path}.group: expected a non-empty string");
                    ok = false;
                }
                else group = g.GetString()!.Trim();
            }
            int? points = null;
            if (item.TryGetProperty("points", out var pt))
            {
                if (pt.ValueKind != JsonValueKind.Number || !pt.TryGetInt32(out var value))
                {
                    errors.Add($"{path}.points: expected a whole number");
                    ok = false;
                }
                else points = value;
            }
            if (name is null || aliases is null) ok = false;
            else items.Add(new StackItem(name, aliases) { Group = group, Points = points });
        }
        return ok ? new StackSettings(items) : null;
    }

    /// <summary>
    /// The optional <c>prune</c> section. Absent means no active rule. Every list item is a bare name or an object with
    /// <c>name</c> and optional <c>aliases</c>; names and aliases are trimmed and keep their spelling.
    /// </summary>
    private static PruneSettings? ReadPrune(JsonElement root, List<string> errors)
    {
        if (!root.TryGetProperty("prune", out _)) return PruneSettings.Default;
        if (!TryObject(root, "prune", "$.prune", errors, out var p)) return null;

        var ok = true;
        var rules = ReadStringList(p, "rules", "$.prune.rules", errors);
        if (rules is null) ok = false;
        else
        {
            for (var k = 0; k < rules.Count; k++)
            {
                if (PruneRules.All.Contains(rules[k])) continue;
                errors.Add($"$.prune.rules[{k}]: unknown rule '{rules[k]}'; known: {string.Join(", ", PruneRules.All)}");
                ok = false;
            }
        }

        var required = new List<StackItem>();
        var primary = new List<StackItem>();
        var flagPrimary = new List<StackItem>();
        var known = new List<StackItem>();
        if (p.TryGetProperty("languages", out var langs))
        {
            if (langs.ValueKind != JsonValueKind.Object) { errors.Add("$.prune.languages: expected an object"); ok = false; }
            else
            {
                ok &= ReadPruneItems(langs, "required", "$.prune.languages.required", required, errors);
                ok &= ReadPruneItems(langs, "primary", "$.prune.languages.primary", primary, errors);
                ok &= ReadPruneItems(langs, "flagPrimary", "$.prune.languages.flagPrimary", flagPrimary, errors);
                if (langs.TryGetProperty("known", out _))
                    ok &= ReadPruneItems(langs, "known", "$.prune.languages.known", known, errors);
            }
        }

        var clouds = new List<StackItem>();
        var keepClouds = new List<StackItem>();
        if (p.TryGetProperty("clouds", out var cl))
        {
            if (cl.ValueKind != JsonValueKind.Object) { errors.Add("$.prune.clouds: expected an object"); ok = false; }
            else
            {
                ok &= ReadPruneItems(cl, "pruneWhenOnly", "$.prune.clouds.pruneWhenOnly", clouds, errors);
                ok &= ReadPruneItems(cl, "keepWhenNamed", "$.prune.clouds.keepWhenNamed", keepClouds, errors);
            }
        }

        ok &= NoRepeatedTerms(clouds, "$.prune.clouds.pruneWhenOnly", errors);
        ok &= NoRepeatedTerms(keepClouds, "$.prune.clouds.keepWhenNamed", errors);

        // A keep-cloud term (name or alias) may not also be a term of the prune list.
        foreach (var item in keepClouds)
        {
            foreach (var term in item.Aliases.Prepend(item.Name))
            {
                if (PruneSettings.Match(clouds, term) is null) continue;
                errors.Add($"$.prune.clouds.keepWhenNamed: '{term}' is also in pruneWhenOnly");
                ok = false;
            }
        }

        var platforms = new List<StackItem>();
        ok &= ReadPruneItems(p, "platforms", "$.prune.platforms", platforms, errors);
        ok &= NoRepeatedTerms(platforms, "$.prune.platforms", errors);

        if (!ok) return null;

        // A term (name or alias) may sit in only one of the three language lists.
        var seen = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (listName, list) in new[] { ("required", required), ("primary", primary), ("flagPrimary", flagPrimary) })
        {
            var inThisList = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var item in list)
            {
                foreach (var term in item.Aliases.Prepend(item.Name))
                {
                    if (seen.TryGetValue(term, out var other) && other != listName)
                    {
                        errors.Add($"$.prune.languages: '{term}' is in both {other} and {listName}");
                        ok = false;
                    }
                    inThisList.Add(term);
                }
            }
            foreach (var term in inThisList) seen.TryAdd(term, listName);
        }

        var active = rules!;
        if (active.Contains(PruneRules.Language) && required.Count == 0 && primary.Count == 0)
        {
            errors.Add("$.prune.languages: the language rule needs required or primary languages");
            ok = false;
        }
        if (active.Contains(PruneRules.Cloud) && clouds.Count == 0)
        {
            errors.Add("$.prune.clouds.pruneWhenOnly: the cloud rule needs a list of clouds");
            ok = false;
        }
        if (active.Contains(PruneRules.EnterprisePlatform) && platforms.Count == 0)
        {
            errors.Add("$.prune.platforms: the enterprise_platform rule needs a list of platforms");
            ok = false;
        }
        return ok
            ? new PruneSettings(active, new LanguageLists(required, primary, flagPrimary) { Known = known }, clouds, platforms) { CloudsKeepWhenNamed = keepClouds }
            : null;
    }

    /// <summary>Adds an error for each term (name or alias, ignoring case) that appears twice in <paramref name="items"/>.</summary>
    private static bool NoRepeatedTerms(List<StackItem> items, string path, List<string> errors)
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var ok = true;
        foreach (var item in items)
        {
            foreach (var term in item.Aliases.Where(a => !string.Equals(a, item.Name, StringComparison.OrdinalIgnoreCase)).Prepend(item.Name))
            {
                if (seen.Add(term)) continue;
                errors.Add($"{path}: '{term}' appears more than once");
                ok = false;
            }
        }
        return ok;
    }

    /// <summary>Reads an optional list of bare names or <c>{ name, aliases? }</c> objects into <paramref name="into"/>.</summary>
    private static bool ReadPruneItems(JsonElement parent, string name, string path, List<StackItem> into, List<string> errors)
    {
        if (!parent.TryGetProperty(name, out var arr)) return true;
        if (arr.ValueKind != JsonValueKind.Array) { errors.Add($"{path}: expected an array"); return false; }
        var ok = true;
        var k = 0;
        foreach (var e in arr.EnumerateArray())
        {
            var itemPath = $"{path}[{k++}]";
            string? itemName = null;
            var aliases = new List<string>();
            if (e.ValueKind == JsonValueKind.String) itemName = e.GetString();
            else if (e.ValueKind == JsonValueKind.Object)
            {
                itemName = e.TryGetProperty("name", out var n) && n.ValueKind == JsonValueKind.String ? n.GetString() : null;
                if (e.TryGetProperty("aliases", out var al))
                {
                    if (al.ValueKind != JsonValueKind.Array) { errors.Add($"{itemPath}.aliases: expected an array of strings"); ok = false; }
                    else
                    {
                        var a = 0;
                        foreach (var x in al.EnumerateArray())
                        {
                            var v = x.ValueKind == JsonValueKind.String ? x.GetString()!.Trim() : "";
                            if (v.Length == 0) { errors.Add($"{itemPath}.aliases[{a}]: expected a non-empty string"); ok = false; }
                            else aliases.Add(v);
                            a++;
                        }
                    }
                }
            }
            else { errors.Add($"{itemPath}: expected a name or an object with a name"); ok = false; continue; }

            if (string.IsNullOrWhiteSpace(itemName)) { errors.Add($"{itemPath}: expected a non-empty name"); ok = false; continue; }
            into.Add(new StackItem(itemName.Trim(), aliases));
        }
        return ok;
    }

    private static readonly string[] KnownSources =
        ["greenhouse", "ashby", "lever", "workday", "smartrecruiters", "workable", "rippling"];

    private static readonly Regex MultiWord = new(@"\S[\s-]+\S", RegexOptions.CultureInvariant);

    private static MetroSettings? ReadMetro(JsonElement root, List<string> errors)
    {
        if (!TryObject(root, "metro", "$.metro", errors, out var m)) return null;
        if (!m.TryGetProperty("places", out var arr)) { errors.Add("$.metro.places: required field is missing"); return null; }
        if (arr.ValueKind != JsonValueKind.Array) { errors.Add("$.metro.places: expected an array"); return null; }

        var places = new List<MetroPlace>();
        var ok = true;
        var k = 0;
        foreach (var item in arr.EnumerateArray())
        {
            var path = $"$.metro.places[{k++}]";
            if (item.ValueKind != JsonValueKind.Object) { errors.Add($"{path}: expected an object"); ok = false; continue; }
            var name = ReadNonEmptyString(item, "name", path + ".name", errors);
            IReadOnlyList<string>? state = null;
            if (!item.TryGetProperty("requiresState", out var st))
            {
                errors.Add($"{path}.requiresState: required field is missing (use null for none)");
                ok = false;
            }
            else if (st.ValueKind == JsonValueKind.Array)
            {
                var tokens = new List<string>();
                foreach (var e in st.EnumerateArray())
                {
                    if (e.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(e.GetString())) tokens.Add(e.GetString()!.Trim());
                    else { tokens.Clear(); break; }
                }
                if (tokens.Count == 0 || tokens.Count != st.GetArrayLength())
                {
                    errors.Add($"{path}.requiresState: expected null or a non-empty array of non-empty state tokens");
                    ok = false;
                }
                else state = tokens;
            }
            else if (st.ValueKind != JsonValueKind.Null)
            {
                errors.Add($"{path}.requiresState: expected null or a non-empty array of non-empty state tokens");
                ok = false;
            }
            if (name is null) ok = false;
            else places.Add(new MetroPlace(name, state));
        }
        string? home = null;
        if (m.TryGetProperty("homeState", out var hs) && hs.ValueKind != JsonValueKind.Null)
        {
            var code = hs.ValueKind == JsonValueKind.String ? hs.GetString()!.Trim().ToUpperInvariant() : null;
            if (code is not null && UsStates.Codes.Contains(code, StringComparer.Ordinal)) home = code;
            else { errors.Add("$.metro.homeState: expected a US state code"); ok = false; }
        }
        var unclearIsIneligible = false;
        if (m.TryGetProperty("unclearIsIneligible", out var ui) && ui.ValueKind != JsonValueKind.Null)
        {
            if (ui.ValueKind is JsonValueKind.True or JsonValueKind.False) unclearIsIneligible = ui.GetBoolean();
            else { errors.Add("$.metro.unclearIsIneligible: expected true, false or null"); ok = false; }
        }
        return ok ? new MetroSettings(places) { HomeState = home, UnclearIsIneligible = unclearIsIneligible } : null;
    }

    private static List<string>? ReadNonEmptyStringList(JsonElement parent, string name, string path, List<string> errors)
    {
        var list = ReadStringList(parent, name, path, errors);
        if (list is null) return null;
        if (list.Count == 0) { errors.Add($"{path}: must not be empty"); return null; }
        for (var k = 0; k < list.Count; k++)
        {
            if (string.IsNullOrWhiteSpace(list[k])) { errors.Add($"{path}[{k}]: expected a non-empty string"); return null; }
        }
        return list;
    }

    private static void CheckRegex(string pattern, string path, List<string> errors)
    {
        Regex regex;
        try
        {
            regex = new Regex(pattern, TitleRules.PatternOptions, RegexTimeout);
        }
        catch (ArgumentException ex)
        {
            errors.Add($"{path}: invalid regex ({ex.Message})");
            return;
        }

        // A pattern that can match an empty string would match (or, as a keep pattern, blank) every title.
        try
        {
            if (EmptyMatchProbes.Any(probe => regex.Matches(probe).Any(m => m.Length == 0)))
            {
                errors.Add($"{path}: pattern can match an empty string, so it would match every title");
            }
        }
        catch (RegexMatchTimeoutException)
        {
            errors.Add($"{path}: pattern timed out on a short title");
        }
    }

    private static readonly string[] EmptyMatchProbes = ["", "x", "Senior Software Engineer, Platform (.NET)"];

    private static bool TryObject(JsonElement parent, string name, string path, List<string> errors, out JsonElement value)
    {
        value = default;
        if (!parent.TryGetProperty(name, out var v)) { errors.Add($"{path}: required field is missing"); return false; }
        if (v.ValueKind != JsonValueKind.Object) { errors.Add($"{path}: expected an object"); return false; }
        value = v;
        return true;
    }

    private static double? ReadNumber(JsonElement parent, string name, string path, List<string> errors)
    {
        if (!parent.TryGetProperty(name, out var v)) { errors.Add($"{path}: required field is missing"); return null; }
        if (v.ValueKind != JsonValueKind.Number) { errors.Add($"{path}: expected a number"); return null; }
        return v.GetDouble();
    }

    private static string? ReadNonEmptyString(JsonElement parent, string name, string path, List<string> errors)
    {
        if (!parent.TryGetProperty(name, out var v)) { errors.Add($"{path}: required field is missing"); return null; }
        if (v.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(v.GetString()))
        {
            errors.Add($"{path}: expected a non-empty string");
            return null;
        }
        return v.GetString();
    }

    private static List<string>? ReadStringList(JsonElement parent, string name, string path, List<string> errors)
    {
        if (!parent.TryGetProperty(name, out var v)) { errors.Add($"{path}: required field is missing"); return null; }
        if (v.ValueKind != JsonValueKind.Array) { errors.Add($"{path}: expected an array of strings"); return null; }
        var list = new List<string>();
        var ok = true;
        var i = 0;
        foreach (var e in v.EnumerateArray())
        {
            if (e.ValueKind != JsonValueKind.String) { errors.Add($"{path}[{i}]: expected a string"); ok = false; }
            else list.Add(e.GetString()!);
            i++;
        }
        return ok ? list : null;
    }
}
