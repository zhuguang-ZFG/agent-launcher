using System.Text.Json;

namespace AgentLauncher.Host.Protocol;

internal static class ContractSemantics
{
    private static readonly string[] SessionPages = ["currentOperations", "terminalReceipts", "pendingApprovals", "inputEntries", "submissions"];

    internal static bool TerminalState(string? state) => state is "succeeded" or "failed" or "cancelled";

    internal static bool IsValid(string name, JsonElement value) =>
        name switch
        {
            "CommandEnvelope" or "EventEnvelope" => !value.Has("attemptId") || value.Has("sessionId"),
            "SessionSnapshot" => ValidSessionSnapshot(value),
            "SessionEvent" => ValidSessionEvent(value),
            "ModelRequestLink" => ValidModelLink(value),
            "ToolEventSource" => value.Text("kind") != "model" || value.Text("sourceModelOperationId") != value.Text("parentPromptOperationId"),
            "InputEntryRequest" or "SessionInputEntry" => ValidInputEntry(value),
            "TerminalWriteRequest" => ValidTerminalBytes(value),
            "RootDrainSnapshot" => ValidRootDrain(value),
            "RestorePreviewRequest" => Unique(Children(value, "externalRefMapping"), item => item.Text("externalRefId")),
            "RestoreSourceSnapshot" => ValidRestoreSource(value),
            "DocumentBindingTransition" => ValidBindingTransition(value),
            "ChangeSetEntry" => ValidChangeSetEntry(value),
            "ContextSnapshot" => value.Text("id") != value.Text("parentContextId") &&
                (!value.Has("compaction") || value.GetProperty("compaction").Text("parentContextId") == value.Text("parentContextId")),
            "EgressPolicy" => value.Text("mode") != "local-only" || value.GetProperty("destinations").GetArrayLength() == 0,
            "HookDefinition" => Unique(Children(value, "capabilityCeiling"), item => item.GetString()) &&
                Unique(Children(value, "sourceRefs"), item => item.Text("id")),
            "BootstrapHello" => Unique(Children(value, "protocolMajors"), item => item.GetDouble()) &&
                Unique(Children(value, "extensionManifestDigests"), item => item.GetString()) && UniqueOfferedContracts(value),
            "BootstrapAgreement" => Unique(Children(value, "contracts"), ContractKey),
            "ExtensionManifest" => UniqueOfferedContracts(value),
            "CommandAvailabilityRequest" => value.GetProperty("context").Integer("contextRevision") ==
                value.GetProperty("query").Integer("selectionRevision") && !value.GetProperty("parametersDraft").Has("action"),
            "CommandAvailability" => ValidCommandAvailability(value),
            "CommandDefinition" => (value.Text("effect") == "action-dependent") == value.Has("actionPolicies") &&
                (!value.Has("actionPolicies") || value.GetProperty("actionPolicies").GetProperty("cases").EnumerateObject().Any()),
            "CommandHelpResult" => ValidCommandHelp(value),
            _ => true,
        };

    private static bool ValidSessionSnapshot(JsonElement snapshot)
    {
        var cursor = EventCursor.Read(snapshot.GetProperty("cursor"));
        if (SessionPages.Any(name => !AtCursor(snapshot.GetProperty(name), cursor)))
            return false;

        var current = PageItems(snapshot, "currentOperations");
        var terminal = PageItems(snapshot, "terminalReceipts");
        var input = PageItems(snapshot, "inputEntries");
        var submissions = PageItems(snapshot, "submissions");
        var sessionId = snapshot.Text("sessionId");
        return current.All(receipt => !TerminalState(receipt.Text("state"))) &&
            terminal.All(receipt => TerminalState(receipt.Text("state"))) &&
            Unique(current.Concat(terminal), receipt => receipt.Text("operationId")) &&
            Unique(PageItems(snapshot, "pendingApprovals"), approval => approval.Text("approvalId")) &&
            Unique(input, entry => entry.Text("entryId")) &&
            Unique(submissions, submission => submission.Text("operationId")) &&
            submissions.All(submission => submission.Text("sessionId") == sessionId) &&
            input.All(entry => entry.Text("sessionId") == sessionId &&
                entry.Integer("admissionEpoch") <= snapshot.Integer("admissionEpoch"));
    }

    private static bool ValidSessionEvent(JsonElement value)
    {
        var payload = value.GetProperty("payload");
        var operationId = value.Text("operationId");
        var receipt = payload.Field("receipt");
        if (payload.Has("receipt") && receipt.Text("operationId") != operationId)
            return false;

        var submission = payload.Field("submission");
        var error = receipt.Field("error");
        var source = payload.Field("source");
        return value.Text("kind") switch
        {
            "accepted" => receipt.Text("state") == "accepted" &&
                (!payload.Has("submission") || (submission.Text("operationId") == operationId &&
                    submission.Text("sessionId") == value.Text("sessionId"))),
            "settled" => TerminalState(receipt.Text("state")),
            "error" => !receipt.Has("error") ||
                (error.Text("code") == payload.Text("code") && error.Text("diagnosticId") == payload.Text("diagnosticId")),
            "approval" => payload.GetProperty("approval").Text("operationId") == operationId,
            "metadata" => payload.Has("title") || payload.Has("projectId") || payload.Has("targetId") || payload.Has("archived"),
            "text" or "tool-candidate" or "model-terminal" or "model-usage" =>
                operationId != payload.Text("parentPromptOperationId"),
            "tool-start" or "tool-update" or "tool-result" => source.Text("kind") != "model" ||
                new HashSet<string?> { operationId, source.Text("sourceModelOperationId"), source.Text("parentPromptOperationId") }.Count == 3,
            _ => true,
        };
    }

    private static bool ValidModelLink(JsonElement link)
    {
        var operation = link.Text("operationId");
        var parent = link.Text("parentPromptOperationId");
        var previous = link.Text("previousModelOperationId");
        return operation != parent && (link.Integer("requestOrdinal") == 1
            ? previous is null
            : previous is not null && previous != operation && previous != parent);
    }

    private static bool ValidInputEntry(JsonElement entry) =>
        (entry.Text("mode") == "steer") == entry.Has("targetAttemptId") &&
        (entry.Text("state") is not ("consuming" or "consumed") || entry.Has("promptOperationId"));

    private static bool ValidTerminalBytes(JsonElement request)
    {
        var encoded = request.Text("bytesBase64")!;
        byte[] bytes;
        try
        {
            bytes = Convert.FromBase64String(encoded);
        }
        catch (FormatException)
        {
            return false;
        }
        return bytes.Length is > 0 and <= 256 * 1024 && Convert.ToBase64String(bytes) == encoded &&
            WireJson.Hash(bytes) == request.Text("bytesDigest");
    }

    private static bool ValidRootDrain(JsonElement root)
    {
        var page = root.GetProperty("currentOperations");
        var items = Children(page, "items");
        return (root.Text("state") == "ready" || !root.GetProperty("inputAccepting").GetBoolean()) &&
            AtCursor(page, EventCursor.Read(root.GetProperty("cursor"))) &&
            Unique(items, receipt => receipt.Text("operationId")) && items.All(receipt => !TerminalState(receipt.Text("state")));
    }

    private static bool ValidRestoreSource(JsonElement value)
    {
        var locator = value.GetProperty("locator");
        return (locator.Text("kind") != "catalog" || locator.Text("backupId") == value.Text("backupId")) &&
            Unique(Children(value, "files"), file => file.Text("relativePath"));
    }

    private static bool ValidBindingTransition(JsonElement value)
    {
        var target = value.GetProperty("to");
        return value.Integer("nextBindingRevision") == value.Integer("expectedBindingRevision") + 1 &&
            (target.Text("state") != "deleted" || value.Text("fromPath") == target.Text("previousPath"));
    }

    private static bool ValidChangeSetEntry(JsonElement entry)
    {
        var kind = entry.Text("kind");
        var documents = entry.GetProperty("expectedDocuments");
        var source = Children(documents, "source");
        if (!Unique(source, document => document.Text("bufferId")))
            return false;
        if (kind is not ("rename" or "delete"))
            return true;
        if (!entry.Has("bindingTransitions") || (kind == "rename" && (!entry.Has("destination") || !documents.Has("destination"))))
            return false;

        var transitions = Children(entry, "bindingTransitions");
        var byBuffer = source.ToDictionary(document => document.Text("bufferId")!, StringComparer.Ordinal);
        return transitions.Count() == byBuffer.Count && Unique(transitions, transition => transition.Text("bufferId")) &&
            transitions.All(transition =>
            {
                var target = transition.GetProperty("to");
                return byBuffer.TryGetValue(transition.Text("bufferId")!, out var document) &&
                    transition.Integer("expectedBindingRevision") == document.Integer("bindingRevision") &&
                    transition.Text("fromPath") == entry.Text("path") &&
                    (kind == "rename"
                        ? target.Text("state") == "bound" && target.Text("path") == entry.Text("destination")
                        : target.Text("state") == "deleted" && target.Text("previousPath") == entry.Text("path"));
            });
    }

    private static bool ValidCommandAvailability(JsonElement value)
    {
        var issues = value.GetProperty("issues").GetArrayLength();
        return value.Integer("contextRevision") == value.GetProperty("query").Integer("selectionRevision") &&
            (value.Text("state") switch
            {
                "available" => issues == 0,
                "needs-input" => issues > 0 && value.Has("reasonCode") && value.Has("explanation"),
                _ => value.Has("reasonCode") && value.Has("explanation"),
            });
    }

    private static bool ValidCommandHelp(JsonElement result)
    {
        var overview = result.GetProperty("overview");
        return result.Text("commandId") == overview.Text("commandId") &&
            result.Text("commandVersion") == overview.Text("commandVersion") &&
            result.Text("definitionDigest") == overview.Text("definitionDigest");
    }

    private static bool AtCursor(JsonElement page, EventCursor cursor) =>
        !page.Has("nextPage") || EventCursor.Read(page.GetProperty("nextPage").GetProperty("atCursor")) == cursor;

    private static JsonElement.ArrayEnumerator PageItems(JsonElement parent, string name) => Children(parent.GetProperty(name), "items");

    private static JsonElement.ArrayEnumerator Children(JsonElement parent, string name) => parent.GetProperty(name).EnumerateArray();

    private static (string?, string?) ContractKey(JsonElement contract) => (contract.Text("id"), contract.Text("apiVersion"));

    private static bool UniqueOfferedContracts(JsonElement value) =>
        Unique(Children(value, "requiredContracts").Concat(Children(value, "optionalContracts")), ContractKey);

    private static bool Unique<TKey>(IEnumerable<JsonElement> items, Func<JsonElement, TKey> key) =>
        items.Select(key).Distinct().Count() == items.Count();
}
