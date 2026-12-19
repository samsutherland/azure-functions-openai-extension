// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using System.Reflection;
using Microsoft.Azure.WebJobs.Extensions.OpenAI.Assistants;
using Microsoft.Azure.WebJobs.Host.Executors;
using Microsoft.Extensions.Logging.Abstractions;
using Newtonsoft.Json.Linq;
using OpenAI.Chat;
using Xunit;

namespace Microsoft.Azure.WebJobs.Extensions.OpenAI.Tests.Assistants;

/// <summary>
/// Exercises the caller-authorization contract through the real <see cref="AssistantSkillManager"/>
/// (not a mocked invoker), and checks that sign-in material is kept out of invoke strings.
/// </summary>
public class CallerAuthorizationPipelineTests
{
    const string Operation = "AuthorizeAssistantCallerSkill";
    const string Grant =
        """{"schemaVersion":1,"operation":"AuthorizeAssistantCallerSkill","authorized":true,"actorId":7,"toolArgumentOverrides":{"userId":7,"externalUserId":"ext-a"}}""";

    sealed class StringSkillExecutor : ITriggeredFunctionExecutor
    {
        readonly string result;

        public StringSkillExecutor(string result) => this.result = result;

        public SkillInvocationContext? Context { get; private set; }

        public async Task<FunctionResult> TryExecuteAsync(TriggeredFunctionData input, CancellationToken cancellationToken)
        {
            this.Context = (SkillInvocationContext)input.TriggerValue;
#pragma warning disable CS0618
            await input.InvokeHandler(() => Task.FromResult<object>(this.result));
#pragma warning restore CS0618
            return new FunctionResult(true);
        }
    }

    static void SkillParameter(string input) { }

    static (IAssistantSkillInvoker Invoker, StringSkillExecutor Executor) Manager(string skillResult)
    {
        var manager = new AssistantSkillManager(NullLoggerFactory.Instance);
        var executor = new StringSkillExecutor(skillResult);
        ParameterInfo parameter = typeof(CallerAuthorizationPipelineTests)
            .GetMethod(nameof(SkillParameter), BindingFlags.NonPublic | BindingFlags.Static)!
            .GetParameters()[0];
        manager.RegisterSkill(Operation, new AssistantSkillTriggerAttribute("internal"), parameter, executor);
        manager.RegisterSkill("GetUserDetailsSkill", new AssistantSkillTriggerAttribute("details"), parameter, executor);
        return (manager, executor);
    }

    [Fact]
    public async Task RealSkillManagerOutput_ForStringGrant_ParsesAsScope()
    {
        var (invoker, _) = Manager(Grant);

        string? output = await invoker.InvokeAsync(
            ChatToolCall.CreateFunctionToolCall(AssistantCallerScope.AuthorizationCallId, Operation, BinaryData.FromString("{}")),
            CancellationToken.None);

        AssistantCallerScope? scope = AssistantCallerScope.Parse(output, Operation);
        Assert.NotNull(scope);
        Assert.Equal(7, scope!.ActorId);
    }

    [Fact]
    public async Task AuthorizationCall_IsMarkedForInvokeStringRedaction()
    {
        var (invoker, executor) = Manager(Grant);

        await invoker.InvokeAsync(
            ChatToolCall.CreateFunctionToolCall(AssistantCallerScope.AuthorizationCallId, Operation, BinaryData.FromString("{}")),
            CancellationToken.None);

        Assert.True(executor.Context!.RedactInvokeString);
    }

    [Fact]
    public async Task ModelToolCall_IsNotRedacted()
    {
        var (invoker, executor) = Manager("ok");

        await invoker.InvokeAsync(
            ChatToolCall.CreateFunctionToolCall("call_abc", "GetUserDetailsSkill", BinaryData.FromString("{}")),
            CancellationToken.None);

        Assert.False(executor.Context!.RedactInvokeString);
    }

    [Fact]
    public void SkillInvokeString_RedactsSensitiveInput()
    {
        const string input = """{"assistantId":"a","requestContext":"{\"authorization\":\"Bearer secret-token\"}"}""";

        Assert.DoesNotContain("secret-token", AssistantSkillTriggerBindingProvider.SkillInvokeString(input, redact: true));
        Assert.Equal(input, AssistantSkillTriggerBindingProvider.SkillInvokeString(input, redact: false));
    }

    [Fact]
    public void PostAttributeInvokeString_OmitsCallerContext()
    {
        var attribute = new AssistantPostAttribute("asst-a", "hello")
        {
            CollectionName = "ChatState",
            ChatStorageConnectionSetting = "AzureWebJobsStorage",
            CallerAuthorizationOperation = Operation,
            CallerAuthorizationContext = """{"authorization":"Bearer secret-token","x-ms-client-principal":"cHJpbmNpcGFs"}""",
        };

        string invokeString = ((Microsoft.Azure.WebJobs.Description.IAttributeInvokeDescriptor<AssistantPostAttribute>)attribute).ToInvokeString();

        Assert.DoesNotContain("secret-token", invokeString);
        Assert.DoesNotContain("cHJpbmNpcGFs", invokeString);
        JObject json = JObject.Parse(invokeString);
        Assert.Equal("asst-a", json["Id"]!.Value<string>());
        Assert.Equal(Operation, json["CallerAuthorizationOperation"]!.Value<string>());
    }

    [Fact]
    public void PostAttributeFromInvokeString_RestoresBindingWithoutContext()
    {
        var attribute = new AssistantPostAttribute("asst-a", "hello")
        {
            CollectionName = "Chats",
            ChatStorageConnectionSetting = "Storage",
            CallerAuthorizationOperation = Operation,
            CallerAuthorizationContext = "secret",
        };
        var descriptor = (Microsoft.Azure.WebJobs.Description.IAttributeInvokeDescriptor<AssistantPostAttribute>)attribute;

        AssistantPostAttribute restored = descriptor.FromInvokeString(descriptor.ToInvokeString());

        Assert.Equal("asst-a", restored.Id);
        Assert.Equal("hello", restored.UserMessage);
        Assert.Equal("Chats", restored.CollectionName);
        Assert.Equal("Storage", restored.ChatStorageConnectionSetting);
        Assert.Equal(Operation, restored.CallerAuthorizationOperation);
        Assert.Null(restored.CallerAuthorizationContext);
    }
}
