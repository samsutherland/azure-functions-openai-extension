// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using Newtonsoft.Json;
using OpenAI.Chat;

namespace Microsoft.Azure.WebJobs.Extensions.OpenAI.Assistants;

/// <summary>
/// Wraps the skill invoker for one authorized turn: hides the caller-authorization
/// operation from the model, refuses calls to it, and forces every other call's
/// identity arguments to the verified actor.
/// </summary>
internal sealed class CallerScopedSkillInvoker : IAssistantSkillInvoker
{
    readonly IAssistantSkillInvoker inner;
    readonly AssistantCallerScope scope;

    public CallerScopedSkillInvoker(IAssistantSkillInvoker inner, AssistantCallerScope scope)
    {
        this.inner = inner ?? throw new ArgumentNullException(nameof(inner));
        this.scope = scope ?? throw new ArgumentNullException(nameof(scope));
    }

    public IList<ChatTool>? GetFunctionsDefinitions()
    {
        IList<ChatTool>? tools = this.inner.GetFunctionsDefinitions();
        return tools?.Where(tool => !this.IsAuthorizationOperation(tool.FunctionName)).ToList();
    }

    public Task<string?> InvokeAsync(ChatToolCall call, CancellationToken cancellationToken)
    {
        if (this.IsAuthorizationOperation(call.FunctionName))
        {
            return Task.FromResult<string?>(Refused("The operation is not available to the assistant."));
        }

        string? arguments = this.scope.ApplyOverrides(call.FunctionArguments?.ToString());
        if (arguments is null)
        {
            return Task.FromResult<string?>(Refused("Tool arguments must be a JSON object."));
        }

        ChatToolCall scoped = ChatToolCall.CreateFunctionToolCall(
            call.Id,
            call.FunctionName,
            BinaryData.FromString(arguments));
        return this.inner.InvokeAsync(scoped, cancellationToken);
    }

    bool IsAuthorizationOperation(string? name) =>
        string.Equals(name, this.scope.Operation, StringComparison.OrdinalIgnoreCase);

    static string Refused(string reason) =>
        JsonConvert.SerializeObject(new { error = "tool_call_refused", reason });
}
