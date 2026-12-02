namespace Reqnroll.IdeSupport.LSP.Core.Bindings;

/// <summary>
/// Fills in the attribute arguments that source-level discovery could not evaluate (see
/// <see cref="ProjectBinding.Unresolved"/>) from the bindings the re-parse replaces. After a
/// build those are the connector's bindings, which carry the compiled values; after an earlier
/// re-parse they are bindings that already received those values here. Locations and line numbers
/// always come from the fresh parse.
/// </summary>
/// <remarks>
/// <para>
/// A parsed binding is paired with a replaced one only when the pairing is unambiguous. Both must
/// belong to the same method (the identity <see cref="ProjectBindingRegistry.ReplaceBindings"/>
/// uses for its own supersede check) and have the same step type or hook type. Among those, a
/// parsed step definition whose expression is known claims the replaced binding with the same
/// expression. The parsed step definitions whose expression is unknown are then paired with the
/// replaced bindings left over: one with one, or several by attribute line order when every
/// leftover binding has a known attribute line. Hooks carry no attribute line, so they are only
/// paired one with one. Anything else stays unresolved.
/// </para>
/// <para>
/// A value is only taken from a replaced binding that is itself valid and whose value for that
/// argument came from the compiled assembly (<see cref="ProjectBinding.CompiledValues"/>). So an
/// unresolved value never replaces another unresolved one, a binding the connector reported an
/// error for is not used, and a literal the user has just replaced with a constant is not kept as
/// that constant's value. If the constant itself is edited, the value taken here is stale until
/// the next build brings the compiled value.
/// </para>
/// </remarks>
internal static class UnresolvedArgumentCarryOver
{
    /// <summary>Returns <paramref name="parsed"/>, with unresolved arguments filled in where a replaced binding supplies them.</summary>
    public static IReadOnlyList<ProjectStepDefinitionBinding> Apply(
        IReadOnlyList<ProjectStepDefinitionBinding> parsed,
        IEnumerable<ProjectStepDefinitionBinding> replaced,
        Func<ProjectBindingImplementation, string> identity)
    {
        if (parsed.All(sd => sd.Unresolved == BindingArguments.None))
            return parsed;

        var replacedByKey = replaced
            .GroupBy(sd => (sd.StepDefinitionType, Identity: identity(sd.Implementation)))
            .ToDictionary(g => g.Key, g => g.ToList());

        var result = parsed.ToArray();
        var indexesByKey = Enumerable.Range(0, result.Length)
            .GroupBy(i => (result[i].StepDefinitionType, Identity: identity(result[i].Implementation)));

        foreach (var group in indexesByKey)
        {
            if (group.All(i => result[i].Unresolved == BindingArguments.None)
                || !replacedByKey.TryGetValue(group.Key, out var pool))
                continue;

            pool = new List<ProjectStepDefinitionBinding>(pool);

            // A known expression claims its own predecessor, so it cannot be handed to an unknown one.
            var unknownExpression = new List<int>();
            foreach (var i in group)
            {
                if (result[i].HasUnresolvedExpression)
                {
                    unknownExpression.Add(i);
                    continue;
                }

                var predecessor = pool.FirstOrDefault(p => SameExpression(p.SpecifiedExpression, result[i].SpecifiedExpression));
                if (predecessor == null)
                    continue;

                pool.Remove(predecessor);
                result[i] = Merge(result[i], predecessor);
            }

            foreach (var (index, predecessor) in PairByOrder(unknownExpression, pool))
                result[index] = Merge(result[index], predecessor);
        }

        return result;
    }

    /// <summary>Returns <paramref name="parsed"/>, with unresolved arguments filled in where a replaced hook supplies them.</summary>
    public static IReadOnlyList<ProjectHookBinding> Apply(
        IReadOnlyList<ProjectHookBinding> parsed,
        IEnumerable<ProjectHookBinding> replaced,
        Func<ProjectBindingImplementation, string> identity)
    {
        if (parsed.All(h => h.Unresolved == BindingArguments.None))
            return parsed;

        var replacedByKey = replaced
            .GroupBy(h => (h.HookType, Identity: identity(h.Implementation)))
            .ToDictionary(g => g.Key, g => g.ToList());

        var result = parsed.ToArray();
        var indexesByKey = Enumerable.Range(0, result.Length)
            .GroupBy(i => (result[i].HookType, Identity: identity(result[i].Implementation)));

        foreach (var group in indexesByKey)
        {
            var indexes = group.ToList();
            if (indexes.Count != 1
                || result[indexes[0]].Unresolved == BindingArguments.None
                || !replacedByKey.TryGetValue(group.Key, out var pool)
                || pool.Count != 1)
                continue;

            result[indexes[0]] = Merge(result[indexes[0]], pool[0]);
        }

        return result;
    }

    /// <summary>
    /// Pairs the parsed bindings at <paramref name="indexes"/> (in attribute order) with
    /// <paramref name="pool"/>: one with one, or several in attribute line order when every pool
    /// entry has a distinct known line. Nothing is paired when the counts differ.
    /// </summary>
    private static IEnumerable<(int Index, ProjectStepDefinitionBinding Predecessor)> PairByOrder(
        List<int> indexes, List<ProjectStepDefinitionBinding> pool)
    {
        if (indexes.Count == 0 || indexes.Count != pool.Count)
            return [];

        if (pool.Count == 1)
            return [(indexes[0], pool[0])];

        var lines = pool.Select(p => p.AttributeSourceLine).ToList();
        if (lines.Any(line => line == null) || lines.Distinct().Count() != lines.Count)
            return [];

        return indexes.Zip(pool.OrderBy(p => p.AttributeSourceLine), (index, predecessor) => (index, predecessor));
    }

    private static bool SameExpression(string? left, string? right) =>
        string.Equals(string.IsNullOrEmpty(left) ? null : left, string.IsNullOrEmpty(right) ? null : right,
            StringComparison.Ordinal);

    private static ProjectStepDefinitionBinding Merge(ProjectStepDefinitionBinding parsed,
        ProjectStepDefinitionBinding predecessor)
    {
        if (!predecessor.IsValid)
            return parsed;

        var carryExpression = parsed.HasUnresolvedExpression && IsCompiled(predecessor, BindingArguments.Expression);
        var carryScope = (parsed.Unresolved & BindingArguments.Scope) != 0 && IsCompiled(predecessor, BindingArguments.Scope);
        if (!carryExpression && !carryScope)
            return parsed;

        var carried = (carryExpression ? BindingArguments.Expression : 0) | (carryScope ? BindingArguments.Scope : 0);
        return new ProjectStepDefinitionBinding(
            parsed.StepDefinitionType,
            carryExpression ? predecessor.Regex : parsed.Regex,
            carryScope ? predecessor.Scope : parsed.Scope,
            parsed.Implementation,
            carryExpression ? predecessor.SpecifiedExpression : parsed.SpecifiedExpression,
            parsed.Error,
            parsed.AttributeSourceLine,
            parsed.ErrorLocation,
            parsed.Unresolved & ~carried,
            parsed.CompiledValues | carried);
    }

    private static ProjectHookBinding Merge(ProjectHookBinding parsed, ProjectHookBinding predecessor)
    {
        // A hook's tags and its [Scope]s make up one scope, so the scope is carried as a whole.
        const BindingArguments hookScope = BindingArguments.Scope | BindingArguments.HookTags;
        var carryScope = (parsed.Unresolved & hookScope) != 0 && predecessor.IsValid && IsCompiled(predecessor, hookScope);
        var carryOrder = parsed.HasUnresolvedOrder && !predecessor.HasUnresolvedOrder
                         && IsCompiled(predecessor, BindingArguments.HookOrder);
        if (!carryScope && !carryOrder)
            return parsed;

        var carried = (carryScope ? hookScope : 0) | (carryOrder ? BindingArguments.HookOrder : 0);
        return new ProjectHookBinding(
            parsed.Implementation,
            carryScope ? predecessor.Scope : parsed.Scope,
            parsed.HookType,
            carryOrder ? predecessor.HookOrder : parsed.HookOrder,
            parsed.Error,
            parsed.ErrorLocation,
            parsed.Unresolved & ~carried,
            parsed.CompiledValues | carried);
    }

    private static bool IsCompiled(ProjectBinding binding, BindingArguments arguments) =>
        (binding.CompiledValues & arguments) == arguments;
}
