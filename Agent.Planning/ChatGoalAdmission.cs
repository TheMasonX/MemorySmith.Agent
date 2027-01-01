namespace Agent.Planning;

using Agent.Core;

/// <summary>Resolve the entire request before replacing any active work.</summary>
public static class ChatGoalAdmission
{
    public static async Task<IGoal?> ResolveAsync(IGoalFactory factory, GoalRequest request,
        IReadOnlyList<string>? next, CancellationToken ct)
    {
        if (request is PlaceGoalRequest first && next is { Count: > 0 }
            && next.All(s => s.StartsWith("place ", StringComparison.OrdinalIgnoreCase)))
            return ChatConstruction.CreateLayout(first, next.ToArray());

        if (next is { Count: >= TaskSequenceGoal.MaxSteps }) return null;
        var steps = new List<IGoal>();
        var goal = await factory.CreateAsync(request.GoalName, request.Parameters, ct);
        if (goal is null) return null;
        steps.Add(goal);
        foreach (var command in next ?? [])
        {
            var step = IntentManager.ParseCommandString(command);
            if (step is null) return null;
            var resolved = await factory.CreateAsync(step.GoalName, step.Parameters, ct);
            if (resolved is null) return null;
            steps.Add(resolved);
        }
        return steps.Count == 1 ? goal : new TaskSequenceGoal(steps);
    }
}
