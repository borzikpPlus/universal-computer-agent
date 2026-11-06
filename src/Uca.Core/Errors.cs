namespace Uca.Core;

public static class ErrorCodes
{
    public const string BadArgs = "BAD_ARGS";
    public const string TargetNotFound = "TARGET_NOT_FOUND";
    public const string AmbiguousTarget = "AMBIGUOUS_TARGET";
    public const string StaleRef = "STALE_REF";
    public const string NotInteractable = "NOT_INTERACTABLE";
    public const string FocusLost = "FOCUS_LOST";
    public const string AppHung = "APP_HUNG";
    public const string AppBusy = "APP_BUSY";
    public const string ElevatedTarget = "ELEVATED_TARGET";
    public const string OtherDesktop = "OTHER_DESKTOP";
    public const string WindowHidden = "WINDOW_HIDDEN";
    public const string Timeout = "TIMEOUT";
    public const string Cancelled = "CANCELLED";
    public const string UserActive = "USER_ACTIVE";
    public const string UserBusy = "USER_BUSY";
    public const string PausedByUser = "PAUSED_BY_USER";
    /// <summary>A burst reached the shield's hard cap: stopped before its input could mix with the user's.</summary>
    public const string ShieldExpired = "SHIELD_EXPIRED";
    public const string Disabled = "DISABLED";
    public const string ConfirmationDenied = "CONFIRMATION_DENIED";
    public const string ConfirmationTimeout = "CONFIRMATION_TIMEOUT";
    /// <summary>Approved, but the window, page or element changed before the action ran: nothing was done.</summary>
    public const string ConfirmationStale = "CONFIRMATION_STALE";
    public const string PolicyBlocked = "POLICY_BLOCKED";
    public const string Busy = "BUSY";
    public const string CaptureFailed = "CAPTURE_FAILED";
    public const string CaptureBlocked = "CAPTURE_BLOCKED";
    public const string Occluded = "OCCLUDED";
    public const string ActionFailed = "ACTION_FAILED";
    public const string Internal = "INTERNAL";
}

public sealed class UcaException(string code, string message, bool retryable = false) : Exception(message)
{
    public string Code { get; } = code;
    public bool Retryable { get; } = retryable;
    /// <summary>Short state excerpt to spare Claude a follow-up observe call.</summary>
    public string? Context { get; init; }
    /// <summary>A fresh view of the window (lines with refs, fenced) for a ref that went stale (P1.T8): retry from it.</summary>
    public string? View { get; init; }

    /// <summary>The same error with a fresh view attached.</summary>
    public UcaException WithView(string view) => new(Code, Message, Retryable) { Context = Context, View = view };
}
