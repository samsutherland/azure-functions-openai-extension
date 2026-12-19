// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using Microsoft.Azure.WebJobs.Description;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace Microsoft.Azure.WebJobs.Extensions.OpenAI.Assistants;

[Binding]
[AttributeUsage(AttributeTargets.Parameter)]
public sealed class AssistantPostAttribute : AssistantBaseAttribute, IAttributeInvokeDescriptor<AssistantPostAttribute>
{
    /// <summary>
    /// Initializes a new instance of the <see cref="AssistantPostAttribute"/> class.
    /// </summary>
    /// <param name="id">The assistant identifier.</param>
    /// <param name="userMessage">The user message.</param>
    public AssistantPostAttribute(string id, string userMessage)
    {
        this.Id = id;
        this.UserMessage = userMessage;
    }

    /// <summary>
    /// Gets the ID of the assistant to update.
    /// </summary>
    [AutoResolve]
    public string Id { get; }

    /// <summary>
    /// Gets or sets the user message to OpenAI.
    /// </summary>
    [AutoResolve]
    public string UserMessage { get; }

    /// <summary>
    /// Configuration section name for the table settings for chat storage.
    /// </summary>
    public string? ChatStorageConnectionSetting { get; set; }

    /// <summary>
    /// Table collection name for chat storage.
    /// </summary>
    [AutoResolve]
    public string CollectionName { get; set; } = "ChatState";

    /// <summary>
    /// Optional registered skill that authorizes the caller before the turn starts.
    /// When set, it runs before the conversation is leased, loaded, stored or sent to
    /// the model, and must return a version-1 grant naming the verified actor; anything
    /// else ends the turn with no side effects. The skill is never offered to the model,
    /// and every tool call in the turn has its identity arguments replaced by the actor.
    /// Null preserves existing behavior.
    /// </summary>
    [AutoResolve]
    public string? CallerAuthorizationOperation { get; set; }

    /// <summary>
    /// Server-bound request context passed to <see cref="CallerAuthorizationOperation"/>,
    /// typically <c>{headers}</c>, from which only the sign-in headers are projected.
    /// Never exposed to the model, logged or stored in chat history.
    /// </summary>
    [AutoResolve(ResolutionPolicyType = typeof(CallerAuthorizationContextResolutionPolicy))]
    public string? CallerAuthorizationContext { get; set; }

    /// <summary>
    /// The logged form of this binding. <see cref="CallerAuthorizationContext"/> carries sign-in
    /// headers and is left out, so it never reaches function invocation logs.
    /// </summary>
    string IAttributeInvokeDescriptor<AssistantPostAttribute>.ToInvokeString()
    {
        JObject json = JObject.FromObject(this);
        json.Remove(nameof(this.CallerAuthorizationContext));
        json.Remove(nameof(this.TypeId));
        return json.ToString(Formatting.None);
    }

    /// <summary>
    /// Rebuilds the binding from its logged form. The caller context is not recoverable, so a
    /// replayed turn with <see cref="CallerAuthorizationOperation"/> set is denied (fails closed).
    /// </summary>
    AssistantPostAttribute IAttributeInvokeDescriptor<AssistantPostAttribute>.FromInvokeString(string invokeString)
    {
        AssistantPostAttribute attribute = JsonConvert.DeserializeObject<AssistantPostAttribute>(invokeString)
            ?? throw new ArgumentException("Invalid invoke string.", nameof(invokeString));
        attribute.CallerAuthorizationContext = null;
        return attribute;
    }
}