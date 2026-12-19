// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using Microsoft.Azure.WebJobs.Extensions.OpenAI.Assistants;
using Moq;
using Newtonsoft.Json.Linq;
using OpenAI.Chat;
using Xunit;

namespace Microsoft.Azure.WebJobs.Extensions.OpenAI.Tests.Assistants;

public class AssistantCallerScopeTests
{
    const string Operation = "AuthorizeAssistantCallerSkill";

    const string ValidContract =
        """{"schemaVersion":1,"operation":"AuthorizeAssistantCallerSkill","authorized":true,"actorId":7,"toolArgumentOverrides":{"userId":7,"externalUserId":"ext-a"}}""";

    static AssistantCallerScope Scope() => AssistantCallerScope.Parse(ValidContract, Operation)!;

    [Fact]
    public void Parse_AcceptsValidContract()
    {
        AssistantCallerScope? scope = AssistantCallerScope.Parse(ValidContract, Operation);

        Assert.NotNull(scope);
        Assert.Equal(7, scope!.ActorId);
        Assert.Equal(Operation, scope.Operation);
        Assert.Equal(7, scope.Overrides["userId"]!.Value<int>());
        Assert.Equal("ext-a", scope.Overrides["externalUserId"]!.Value<string>());
    }

    [Fact]
    public void Parse_AcceptsGrantSerializedBySkillManager()
    {
        // AssistantSkillManager returns JsonConvert.SerializeObject(result); a skill that
        // returns a JSON string therefore arrives as a JSON string literal.
        string managerOutput = Newtonsoft.Json.JsonConvert.SerializeObject(ValidContract);

        AssistantCallerScope? scope = AssistantCallerScope.Parse(managerOutput, Operation);

        Assert.NotNull(scope);
        Assert.Equal(7, scope!.ActorId);
    }

    [Fact]
    public void Parse_RejectsDoublyWrappedOrNonObjectString()
    {
        string twice = Newtonsoft.Json.JsonConvert.SerializeObject(Newtonsoft.Json.JsonConvert.SerializeObject(ValidContract));

        Assert.Null(AssistantCallerScope.Parse(twice, Operation));
        Assert.Null(AssistantCallerScope.Parse("\"not json\"", Operation));
        Assert.Null(AssistantCallerScope.Parse("\"[1]\"", Operation));
    }

    [Theory]
    [InlineData("""{"schemaVersion":1,"operation":"AuthorizeAssistantCallerSkill","authorized":false,"actorId":7,"toolArgumentOverrides":{"userId":7}}""")]
    [InlineData("""{"schemaVersion":2,"operation":"AuthorizeAssistantCallerSkill","authorized":true,"actorId":7,"toolArgumentOverrides":{"userId":7}}""")]
    [InlineData("""{"schemaVersion":1,"operation":"SomethingElse","authorized":true,"actorId":7,"toolArgumentOverrides":{"userId":7}}""")]
    [InlineData("""{"schemaVersion":1,"operation":"AuthorizeAssistantCallerSkill","authorized":true,"actorId":0,"toolArgumentOverrides":{"userId":0}}""")]
    [InlineData("""{"schemaVersion":1,"operation":"AuthorizeAssistantCallerSkill","authorized":true,"actorId":7,"toolArgumentOverrides":{"userId":8}}""")]
    [InlineData("""{"schemaVersion":1,"operation":"AuthorizeAssistantCallerSkill","authorized":true,"actorId":7}""")]
    [InlineData("""{"schemaVersion":1,"operation":"AuthorizeAssistantCallerSkill","authorized":"true","actorId":7,"toolArgumentOverrides":{"userId":7}}""")]
    [InlineData("""{"schemaVersion":1,"operation":"AuthorizeAssistantCallerSkill","authorized":true,"actorId":7,"toolArgumentOverrides":{"userId":7,"externalUserId":5}}""")]
    [InlineData("""{"schemaVersion":1,"operation":"AuthorizeAssistantCallerSkill","authorized":true,"actorId":7,"toolArgumentOverrides":{"userId":7,"assistantId":"x"}}""")]
    [InlineData("not json")]
    [InlineData("[]")]
    [InlineData("")]
    [InlineData(null)]
    public void Parse_RejectsInconsistentContract(string? json)
    {
        Assert.Null(AssistantCallerScope.Parse(json, Operation));
    }

    [Fact]
    public void Apply_ReplacesForgedIdentity()
    {
        string? result = Scope().ApplyOverrides("""{"userId":99,"externalUserId":"ext-b","x":1}""");

        JObject json = JObject.Parse(result!);
        Assert.Equal(7, json["userId"]!.Value<int>());
        Assert.Equal("ext-a", json["externalUserId"]!.Value<string>());
        Assert.Equal(1, json["x"]!.Value<int>());
        Assert.Equal(3, json.Properties().Count());
    }

    [Fact]
    public void Apply_RemovesCaseVariantsAndWrapped()
    {
        string? result = Scope().ApplyOverrides(
            """{"UserID":99,"input":"{\"externaluserid\":\"ext-b\",\"USERID\":\"99\",\"y\":2}"}""");

        JObject json = JObject.Parse(result!);
        Assert.Null(json.Property("UserID", StringComparison.Ordinal));
        Assert.Equal(7, json["userId"]!.Value<int>());
        Assert.Equal(JTokenType.String, json["input"]!.Type);
        JObject inner = JObject.Parse(json["input"]!.Value<string>()!);
        Assert.Equal(7, inner["userId"]!.Value<int>());
        Assert.Equal("ext-a", inner["externalUserId"]!.Value<string>());
        Assert.Equal(2, inner["y"]!.Value<int>());
        Assert.Null(inner.Property("externaluserid", StringComparison.Ordinal));
        Assert.Null(inner.Property("USERID", StringComparison.Ordinal));
    }

    [Fact]
    public void Apply_OverridesInsideObjectInput()
    {
        string? result = Scope().ApplyOverrides("""{"input":{"userId":99,"z":3}}""");

        JObject inner = (JObject)JObject.Parse(result!)["input"]!;
        Assert.Equal(7, inner["userId"]!.Value<int>());
        Assert.Equal(3, inner["z"]!.Value<int>());
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData(null)]
    public void Apply_EmptyArgsBecomeOverrides(string? arguments)
    {
        JObject json = JObject.Parse(Scope().ApplyOverrides(arguments)!);

        Assert.Equal(7, json["userId"]!.Value<int>());
        Assert.Equal("ext-a", json["externalUserId"]!.Value<string>());
        Assert.Equal(2, json.Properties().Count());
    }

    [Theory]
    [InlineData("[1]")]
    [InlineData("not json")]
    [InlineData("42")]
    [InlineData("""{"input":"not json"}""")]
    [InlineData("""{"input":"[1]"}""")]
    [InlineData("""{"input":5}""")]
    public void Apply_RejectsNonObject(string arguments)
    {
        Assert.Null(Scope().ApplyOverrides(arguments));
    }

    static Mock<IAssistantSkillInvoker> Inner()
    {
        var inner = new Mock<IAssistantSkillInvoker>();
        inner.Setup(x => x.GetFunctionsDefinitions()).Returns(new List<ChatTool>
        {
            ChatTool.CreateFunctionTool(Operation, "internal"),
            ChatTool.CreateFunctionTool("GetUserDetailsSkill", "user details"),
        });
        return inner;
    }

    static ChatToolCall Call(string name, string args) =>
        ChatToolCall.CreateFunctionToolCall("call-1", name, BinaryData.FromString(args));

    [Fact]
    public void Definitions_HideAuthOperation()
    {
        var invoker = new CallerScopedSkillInvoker(Inner().Object, Scope());

        IList<ChatTool>? tools = invoker.GetFunctionsDefinitions();

        Assert.Equal(new[] { "GetUserDetailsSkill" }, tools!.Select(t => t.FunctionName));
    }

    [Fact]
    public async Task Invoke_AuthOperation_RefusedWithoutInvoking()
    {
        var inner = Inner();
        var invoker = new CallerScopedSkillInvoker(inner.Object, Scope());

        string? result = await invoker.InvokeAsync(Call(Operation, "{}"), CancellationToken.None);

        Assert.Contains("tool_call_refused", result);
        inner.Verify(x => x.InvokeAsync(It.IsAny<ChatToolCall>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task Invoke_AuthOperationCaseVariant_RefusedWithoutInvoking()
    {
        var inner = Inner();
        var invoker = new CallerScopedSkillInvoker(inner.Object, Scope());

        string? result = await invoker.InvokeAsync(Call("authorizeassistantcallerskill", "{}"), CancellationToken.None);

        Assert.Contains("tool_call_refused", result);
        inner.Verify(x => x.InvokeAsync(It.IsAny<ChatToolCall>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task Invoke_UnparseableArgs_RefusedWithoutInvoking()
    {
        var inner = Inner();
        var invoker = new CallerScopedSkillInvoker(inner.Object, Scope());

        string? result = await invoker.InvokeAsync(Call("GetUserDetailsSkill", "not json"), CancellationToken.None);

        Assert.Contains("tool_call_refused", result);
        inner.Verify(x => x.InvokeAsync(It.IsAny<ChatToolCall>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task Invoke_ForwardsRewrittenArgs()
    {
        var inner = Inner();
        ChatToolCall? forwarded = null;
        inner.Setup(x => x.InvokeAsync(It.IsAny<ChatToolCall>(), It.IsAny<CancellationToken>()))
            .Callback<ChatToolCall, CancellationToken>((call, _) => forwarded = call)
            .ReturnsAsync("ok");
        var invoker = new CallerScopedSkillInvoker(inner.Object, Scope());

        string? result = await invoker.InvokeAsync(
            Call("GetUserDetailsSkill", """{"userId":99}"""), CancellationToken.None);

        Assert.Equal("ok", result);
        Assert.NotNull(forwarded);
        Assert.Equal("call-1", forwarded!.Id);
        Assert.Equal("GetUserDetailsSkill", forwarded.FunctionName);
        JObject args = JObject.Parse(forwarded.FunctionArguments.ToString());
        Assert.Equal(7, args["userId"]!.Value<int>());
        Assert.Equal("ext-a", args["externalUserId"]!.Value<string>());
    }
}
