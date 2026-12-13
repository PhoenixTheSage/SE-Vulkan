namespace ClientPlugin.Bootstrap;

// Shared by Display UI and executable tests; persistence only occurs at an accepted close.
public sealed class DisplaySelectionTransaction
{
    public RendererBackend Draft { get; set; }
    public bool OkInProgress { get; private set; }
    public bool AwaitingResolutionConfirmation { get; private set; }
    public bool ResolutionAccepted { get; private set; }
    private readonly string unavailableReason;

    public DisplaySelectionTransaction(RendererBackend initial)
    {
        unavailableReason = CheckVulkan();
        // A scheduled fallback leaves Vulkan active until the next launch.
        bool recoveringOnDx11 =
            BackendRuntime.ActiveBackend == RendererBackend.Dx11 && BackendRuntime.RecoveryRequired;
        Draft = unavailableReason != null || recoveringOnDx11 ? RendererBackend.Dx11 : initial;
    }

    private static string CheckVulkan()
    {
        if (BackendRuntime.ActiveBackend == RendererBackend.Vulkan)
            return null;

        if (!BackendRuntime.DecisionMade)
            return "The early renderer hook did not run.";

        // Recovery allows an explicit retry. Other startup failures last for this session.
        if (BackendRuntime.FellBackToDx11 && !BackendRuntime.RecoveryRequired)
            return BackendRuntime.SelectionSummary;

        // A cached factory can confirm the lazy preload hook on the first Vulkan launch.
        if (
            !BackendRuntime.HookReady
            && !(
                BackendRuntime.LazyPreload
                && BackendRuntime.HookFingerprint == BackendRuntime.NotInspected
            )
        )
            return "The early renderer hook is unavailable.";

        return PulsarCompatibility.Inspect(out string reason) ? null : reason;
    }

    public string VulkanBlockReason() => Draft == RendererBackend.Vulkan ? unavailableReason : null;

    public void BeginOk() { OkInProgress = true; ResolutionAccepted = false; }
    public void BeginResolutionConfirmation() => AwaitingResolutionConfirmation = true;
    public void ConfirmResolution(bool accepted)
    {
        AwaitingResolutionConfirmation = false; ResolutionAccepted = accepted;
        if (!accepted) OkInProgress = false;
    }
    public bool AcceptClose(bool immediate) => immediate ? ResolutionAccepted : OkInProgress && !AwaitingResolutionConfirmation;
    public void EndOk() => OkInProgress = false;
    public void Cancel() { OkInProgress = false; AwaitingResolutionConfirmation = false; ResolutionAccepted = false; }
}
