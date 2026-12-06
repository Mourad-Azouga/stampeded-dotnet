using Stampeded.Interop;

namespace Stampeded;

/// <summary>Lifecycle event names, as every Stampeded runtime spells them.</summary>
public static class JobEvents
{
    public const string Claim = "claim";
    public const string Complete = "complete";
    public const string Retry = "retry";
    public const string Release = "release";
    public const string Discard = "discard";
    /// <summary>Operator action: only from available or retryable, never from a running job.</summary>
    public const string Cancel = "cancel";
    /// <summary>The reaper reclaiming a job from a dead worker.</summary>
    public const string Reclaim = "reclaim";
    /// <summary>Operator action: run a discarded or cancelled job again from scratch.</summary>
    public const string Resurrect = "resurrect";
}

/// <summary>The upstream job state machine, read from the loaded C ABI rather than duplicated in C#.</summary>
public static class JobLifecycle
{
    /// <summary>Every state the loaded library knows, in upstream declaration order.</summary>
    public static IReadOnlyList<string> States => Split(NativeMethods.LifecycleStates(), "lifecycle_states");

    /// <summary>Every event the loaded library knows, in upstream declaration order.</summary>
    public static IReadOnlyList<string> Events => Split(NativeMethods.LifecycleEvents(), "lifecycle_events");

    /// <summary>
    /// Apply an event to a state. Returns false when the transition is illegal and throws
    /// <see cref="StampededException"/> for an event the loaded library does not know.
    /// </summary>
    public static bool TryApply(JobState state, string lifecycleEvent, out JobState next)
    {
        NativeCall.ValidateString(lifecycleEvent, nameof(lifecycleEvent));
        var status = NativeMethods.LifecycleApply(StateName(state), lifecycleEvent, out var pointer);
        if (!NativeCall.Succeeded(status, "lifecycle_apply"))
        {
            next = default;
            return false;
        }
        next = ParseState(NativeCall.String(pointer)
            ?? throw new InvalidOperationException("The native library returned no next state."));
        return true;
    }

    /// <summary>Whether a worker or operator can move a job in this state with this event.</summary>
    public static bool CanApply(JobState state, string lifecycleEvent) => TryApply(state, lifecycleEvent, out _);

    internal static string StateName(JobState state) => Enum.IsDefined(state)
        ? state.ToString().ToLowerInvariant()
        : throw new ArgumentOutOfRangeException(nameof(state), state, "Unknown job state.");

    internal static JobState ParseState(string name) =>
        Enum.TryParse<JobState>(name, ignoreCase: true, out var state) && Enum.IsDefined(state) &&
        StateName(state) == name
            ? state
            : throw new InvalidOperationException($"The native library returned unknown state '{name}'.");

    private static string[] Split(nint pointer, string operation) =>
        (NativeCall.String(pointer) ?? throw new InvalidOperationException($"{operation} returned no list."))
        .Split(',', StringSplitOptions.RemoveEmptyEntries);
}
