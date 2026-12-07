namespace AgentLauncher.Host.Protocol;

public sealed record PromptAdmissionState(long AdmissionEpoch, bool InputAccepting, string? ActivePromptOperationId);
public sealed record FrozenPromptRequest(string OperationId, string RequestDigest);
public sealed record PromptAdmissionRequest(string OperationId, string RequestDigest, long AdmissionEpoch, string Mode);

public static class InputAdmissionChecks
{
    // The caller owns the authorization and transaction around these facts.
    public static string CheckP1Prompt(PromptAdmissionState state, PromptAdmissionRequest request, FrozenPromptRequest? previous)
    {
        if (previous?.OperationId == request.OperationId)
        {
            if (previous.RequestDigest != request.RequestDigest)
                throw new ContractError("OperationConflict");
            return "existing";
        }
        if (request.AdmissionEpoch != state.AdmissionEpoch)
            throw new ContractError("InputAdmissionStale");
        if (request.Mode != "immediate")
            throw new ContractError("CapabilityUnsupported");
        if (!state.InputAccepting || state.ActivePromptOperationId is not null)
            throw new ContractError("ResourceBusy");
        return "new";
    }

    public static bool MatchesSubmission(SubmissionAssociation currentDraft, SubmissionAssociation accepted) => currentDraft == accepted;
}
