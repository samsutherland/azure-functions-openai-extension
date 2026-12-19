// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace Microsoft.Azure.WebJobs.Extensions.OpenAI.Assistants;

/// <summary>
/// The verified actor for one assistant turn, returned by the host application's
/// caller-authorization operation. Every model tool call in the turn is rewritten
/// so that its identity arguments name this actor and no one else.
/// </summary>
internal sealed class AssistantCallerScope
{
    internal const int SchemaVersion = 1;
    internal const string WrappedInputProperty = "input";

    /// <summary>Tool-call id the host uses for the caller-authorization invocation.</summary>
    internal const string AuthorizationCallId = "caller-authorization";

    static readonly string[] IdentityKeys = { "userId", "externalUserId" };

    AssistantCallerScope(string operation, int actorId, JObject overrides)
    {
        this.Operation = operation;
        this.ActorId = actorId;
        this.Overrides = overrides;
    }

    public string Operation { get; }

    public int ActorId { get; }

    public JObject Overrides { get; }

    /// <summary>
    /// Parses a version-1 authorization result. Returns null for anything other than
    /// an explicit, internally consistent grant, so callers fail closed.
    /// </summary>
    internal static AssistantCallerScope? Parse(string? json, string expectedOperation)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return null;
        }

        JObject result;
        try
        {
            JToken token = JToken.Parse(json!);

            // The skill manager serializes skill return values, so a skill that returns
            // JSON text arrives as a JSON string literal. Unwrap exactly one level.
            if (token is JValue { Type: JTokenType.String } text)
            {
                token = JToken.Parse(text.Value<string>() ?? string.Empty);
            }

            if (token is not JObject parsed)
            {
                return null;
            }

            result = parsed;
        }
        catch (JsonReaderException)
        {
            return null;
        }

        if (result["schemaVersion"] is not { Type: JTokenType.Integer } version || version.Value<int>() != SchemaVersion ||
            result["operation"] is not { Type: JTokenType.String } operation ||
            !string.Equals(operation.Value<string>(), expectedOperation, StringComparison.Ordinal) ||
            result["authorized"] is not { Type: JTokenType.Boolean } authorized || !authorized.Value<bool>() ||
            result["actorId"] is not { Type: JTokenType.Integer } actor ||
            result["toolArgumentOverrides"] is not JObject overrides)
        {
            return null;
        }

        int actorId = actor.Value<int>();
        if (actorId <= 0 ||
            overrides["userId"] is not { Type: JTokenType.Integer } userId || userId.Value<int>() != actorId)
        {
            return null;
        }

        foreach (JProperty property in overrides.Properties())
        {
            bool known = property.Name == "userId" ||
                (property.Name == "externalUserId" && property.Value.Type == JTokenType.String);
            if (!known)
            {
                return null;
            }
        }

        return new AssistantCallerScope(expectedOperation, actorId, (JObject)overrides.DeepClone());
    }

    /// <summary>
    /// Returns the tool arguments with every identity key replaced by the verified actor,
    /// at the top level and inside a wrapped <c>input</c> value. Returns null when the
    /// arguments cannot be safely rewritten, in which case the call must not run.
    /// </summary>
    internal string? ApplyOverrides(string? arguments)
    {
        JObject root;
        if (string.IsNullOrWhiteSpace(arguments))
        {
            root = new JObject();
        }
        else if (TryParseObject(arguments, out JObject? parsed))
        {
            root = parsed!;
        }
        else
        {
            return null;
        }

        if (root.TryGetValue(WrappedInputProperty, StringComparison.Ordinal, out JToken? wrapped))
        {
            JToken? rewritten = this.RewriteWrapped(wrapped);
            if (rewritten is null)
            {
                return null;
            }

            root[WrappedInputProperty] = rewritten;
        }

        this.Override(root);
        return root.ToString(Formatting.None);
    }

    JToken? RewriteWrapped(JToken wrapped)
    {
        switch (wrapped.Type)
        {
            case JTokenType.Object:
                var inner = (JObject)wrapped.DeepClone();
                this.Override(inner);
                return inner;
            case JTokenType.String:
                string? text = wrapped.Value<string>();
                JObject innerObject;
                if (string.IsNullOrWhiteSpace(text))
                {
                    innerObject = new JObject();
                }
                else if (!TryParseObject(AssistantSkillArgumentNormalizer.NormalizeSerializedJson(text), out JObject? parsed))
                {
                    return null;
                }
                else
                {
                    innerObject = parsed!;
                }

                this.Override(innerObject);
                return new JValue(innerObject.ToString(Formatting.None));
            default:
                return null;
        }
    }

    void Override(JObject target)
    {
        foreach (JProperty property in target.Properties().ToList())
        {
            if (IdentityKeys.Any(key => string.Equals(key, property.Name, StringComparison.OrdinalIgnoreCase)))
            {
                property.Remove();
            }
        }

        foreach (JProperty property in this.Overrides.Properties())
        {
            target[property.Name] = property.Value.DeepClone();
        }
    }

    static bool TryParseObject(string? text, out JObject? value)
    {
        value = null;
        if (string.IsNullOrWhiteSpace(text))
        {
            return false;
        }

        try
        {
            value = JToken.Parse(text!) as JObject;
            return value is not null;
        }
        catch (JsonReaderException)
        {
            return false;
        }
    }
}
