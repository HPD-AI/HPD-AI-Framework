namespace HPD.RealtimeMedia.Sdk.Contract;

/// <summary>
/// The signaling rules every client relies on: one path with an offer (POST, answered with a call
/// id), a candidate trickle (PATCH, no body back), and a hang-up (DELETE with the call id, no body
/// back), and references that resolve.
/// </summary>
public static class RealtimeMediaSdkIrValidator
{
    /// <summary>The operation that posts an offer.</summary>
    public const string SendOffer = "SendOffer";

    /// <summary>The operation that trickles candidates.</summary>
    public const string SendCandidates = "SendCandidates";

    /// <summary>The operation that ends a call.</summary>
    public const string HangUp = "HangUp";

    /// <summary>Throws <see cref="InvalidDataException"/> listing every rule the IR breaks.</summary>
    public static void Validate(RealtimeMediaSdkIr ir)
    {
        ArgumentNullException.ThrowIfNull(ir);
        var errors = new List<string>();
        var components = ir.Types.ToDictionary(type => type.ComponentId, type => type.Schema, StringComparer.Ordinal);

        RealtimeMediaOperationIr? offer = ir.Operations.SingleOrDefault(operation => operation.OperationId == SendOffer);
        RealtimeMediaOperationIr? candidates = ir.Operations.SingleOrDefault(operation => operation.OperationId == SendCandidates);
        RealtimeMediaOperationIr? hangUp = ir.Operations.SingleOrDefault(operation => operation.OperationId == HangUp);
        if (offer is null || candidates is null || hangUp is null || ir.Operations.Count != 3)
        {
            errors.Add($"The contract must have exactly the operations {SendOffer}, {SendCandidates}, and {HangUp}.");
        }
        else
        {
            if (offer.Method != "POST" || offer.SuccessStatus != 200 || offer.SuccessType?.Kind != "reference")
            {
                errors.Add($"{SendOffer} must be a POST answered with 200 and a response schema.");
            }

            if (candidates.Method != "PATCH" || candidates.SuccessStatus != 204 || candidates.SuccessType is not null)
            {
                errors.Add($"{SendCandidates} must be a PATCH answered with 204 and no body.");
            }

            if (hangUp.Method != "DELETE" || hangUp.SuccessStatus != 204 || hangUp.SuccessType is not null)
            {
                errors.Add($"{HangUp} must be a DELETE answered with 204 and no body.");
            }

            if (offer.Path != candidates.Path || offer.Path != hangUp.Path)
            {
                errors.Add("All operations must share one path, so a client needs a single endpoint URL.");
            }

            RequireProperties(offer.RequestType, ["sdp", "sections", "type", "pc_id", "restart_pc"], SendOffer + " request");
            if (offer.SuccessType is not null)
            {
                RequireProperties(offer.SuccessType, ["sdp", "sections", "type", "pc_id"], SendOffer + " response");
            }

            RequireProperties(candidates.RequestType, ["pc_id", "candidates"], SendCandidates + " request");
            RequireProperties(hangUp.RequestType, ["pc_id"], HangUp + " request", required: true);
        }

        foreach (RealtimeMediaTypeDefinitionIr type in ir.Types)
        {
            Walk(type.Schema, $"components.{type.ComponentId}");
        }

        if (errors.Count > 0)
        {
            throw new InvalidDataException("The signaling contract is not valid:\n- " + string.Join("\n- ", errors));
        }

        void RequireProperties(RealtimeMediaTypeIr type, string[] names, string at, bool required = false)
        {
            RealtimeMediaTypeIr resolved = type.Kind == "reference" && type.Reference is { } id && components.TryGetValue(id, out RealtimeMediaTypeIr? target) ? target : type;
            foreach (string name in names)
            {
                RealtimeMediaPropertyIr? property = resolved.Properties?.FirstOrDefault(property => property.Name == name);
                if (property is null)
                {
                    errors.Add($"{at} lacks '{name}'.");
                }
                else if (required && !property.Required)
                {
                    errors.Add($"{at} must require '{name}'.");
                }
            }
        }

        void Walk(RealtimeMediaTypeIr type, string at)
        {
            if (type.Kind == "reference" && (type.Reference is null || !components.ContainsKey(type.Reference)))
            {
                errors.Add($"{at} references the missing schema '{type.Reference}'.");
            }

            foreach (RealtimeMediaPropertyIr property in type.Properties ?? [])
            {
                Walk(property.Type, $"{at}.{property.Name}");
            }

            if (type.ItemType is { } item)
            {
                Walk(item, at + "[]");
            }
        }
    }
}
