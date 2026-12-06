using System.ClientModel;
using System.IO;
using Azure;
using Azure.Core;
using Azure.Data.Tables;
using Microsoft.Azure.WebJobs.Extensions.OpenAI.Assistants;
using Microsoft.Azure.WebJobs.Extensions.OpenAI.Models;
using Microsoft.Extensions.Azure;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using OpenAI.Chat;
using Xunit;

namespace Microsoft.Azure.WebJobs.Extensions.OpenAI.Tests.Assistants;

public class AssistantConcurrencyTests
{
    [Fact]
    public async Task ConcurrentPostsAcrossServices_UseCommittedHistoryAndUniqueMessageIndices()
    {
        var store = new SharedTableStore();
        var firstStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseFirst = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var histories = new List<string[]>();
        int calls = 0;
        async Task<ClientResult<ChatCompletion>> Complete(IEnumerable<ChatMessage> messages, CancellationToken token)
        {
            lock (histories)
            {
                histories.Add(messages.SelectMany(message => message.Content.Select(part => part.Text)).ToArray());
            }
            int callNumber = Interlocked.Increment(ref calls);
            if (callNumber == 1)
            {
                firstStarted.SetResult();
                await releaseFirst.Task.WaitAsync(token);
            }
            return Completion("reply " + callNumber);
        }
        DefaultAssistantService first = CreateService(store.CreateClient(), Complete);
        DefaultAssistantService second = CreateService(store.CreateClient(), Complete);
        await first.CreateAssistantAsync(new AssistantCreateRequest("same", "instructions"), CancellationToken.None);
        Task<AssistantState> firstPost = first.PostMessageAsync(new AssistantPostAttribute("same", "first"), CancellationToken.None);
        await firstStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Task<AssistantState> secondPost = second.PostMessageAsync(new AssistantPostAttribute("same", "second"), CancellationToken.None);
        try
        {
            await Task.Delay(150);
            Assert.Equal(1, Volatile.Read(ref calls));
        }
        finally
        {
            releaseFirst.SetResult();
            try { await Task.WhenAll(firstPost, secondPost); } catch { }
        }
        AssistantState secondResult = await secondPost;
        Assert.Equal(5, secondResult.TotalMessages);
        Assert.Equal("reply 2", Assert.Single(secondResult.RecentMessages).Content);
        Assert.Equal(new[] { "instructions", "first", "reply 1", "second" }, histories[1]);
        Assert.Equal(5, store.Entities.Count(entity => entity.RowKey.StartsWith("msg")));
    }

    [Fact]
    public async Task DifferentAssistants_CanRunTurnsConcurrently()
    {
        var store = new SharedTableStore();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        DefaultAssistantService first = CreateService(store.CreateClient(), async (_, token) =>
        {
            entered.SetResult();
            await release.Task.WaitAsync(token);
            return Completion("first reply");
        });
        DefaultAssistantService second = CreateService(store.CreateClient(), (_, _) => Task.FromResult(Completion("second reply")));
        await first.CreateAssistantAsync(new AssistantCreateRequest("one", "instructions"), CancellationToken.None);
        await second.CreateAssistantAsync(new AssistantCreateRequest("two", "instructions"), CancellationToken.None);
        Task<AssistantState> pending = first.PostMessageAsync(new AssistantPostAttribute("one", "first"), CancellationToken.None);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        try
        {
            AssistantState result = await second.PostMessageAsync(new AssistantPostAttribute("two", "second"), CancellationToken.None)
                .WaitAsync(TimeSpan.FromSeconds(2));
            Assert.Equal(3, result.TotalMessages);
            Assert.False(pending.IsCompleted);
        }
        finally { release.TrySetResult(); await pending; }
    }

    [Fact]
    public async Task CancelledWaiter_DoesNotInvokeModelOrRemoveOwnersLease()
    {
        var store = new SharedTableStore();
        await using AssistantConversationLease owner = await Acquire(store, "same");
        using var cancellation = new CancellationTokenSource(TimeSpan.FromMilliseconds(50));
        int calls = 0;
        DefaultAssistantService service = CreateService(store.CreateClient(), (_, _) =>
        {
            Interlocked.Increment(ref calls);
            return Task.FromResult(Completion("reply"));
        });
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => service.PostMessageAsync(new AssistantPostAttribute("same", "hello"), cancellation.Token));
        Assert.Equal(0, calls);
        Assert.Single(store.Entities);
        Assert.False(owner.CancellationToken.IsCancellationRequested);
    }

    [Fact]
    public async Task FailedTurn_ReleasesLeaseWithoutReplayingModel()
    {
        var store = new SharedTableStore();
        int calls = 0;
        DefaultAssistantService service = CreateService(store.CreateClient(), (_, _) =>
        {
            Interlocked.Increment(ref calls);
            throw new InvalidOperationException("model failed");
        });
        await service.CreateAssistantAsync(new AssistantCreateRequest("same", "instructions"), CancellationToken.None);
        InvalidOperationException error = await Assert.ThrowsAsync<InvalidOperationException>(() => service.PostMessageAsync(new AssistantPostAttribute("same", "hello"), CancellationToken.None));
        Assert.Equal("model failed", error.Message);
        Assert.Equal(1, calls);
        Assert.DoesNotContain(store.Entities, entity => entity.RowKey == AssistantConversationLease.RowKey);
        Assert.Single(store.Entities, entity => entity.RowKey.StartsWith("msg"));
        await using AssistantConversationLease next = await Acquire(store, "same");
    }

    [Fact]
    public async Task CancelledTurn_ReleasesLeaseAndDoesNotPersistPartialMessages()
    {
        var store = new SharedTableStore();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        DefaultAssistantService service = CreateService(store.CreateClient(), async (_, token) =>
        {
            entered.SetResult();
            await Task.Delay(Timeout.Infinite, token);
            return Completion("unreachable");
        });
        await service.CreateAssistantAsync(new AssistantCreateRequest("same", "instructions"), CancellationToken.None);
        using var cancellation = new CancellationTokenSource();
        Task<AssistantState> turn = service.PostMessageAsync(new AssistantPostAttribute("same", "hello"), cancellation.Token);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => turn);
        Assert.DoesNotContain(store.Entities, entity => entity.RowKey == AssistantConversationLease.RowKey);
        Assert.Single(store.Entities, entity => entity.RowKey.StartsWith("msg"));
    }

    [Fact]
    public async Task CreateResetAcrossServices_WaitsForActiveTurnAndFencesEveryDeleteBatch()
    {
        var store = new SharedTableStore();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        DefaultAssistantService first = CreateService(store.CreateClient(), async (_, token) =>
        {
            entered.SetResult();
            await release.Task.WaitAsync(token);
            return Completion("reply");
        });
        DefaultAssistantService second = CreateService(store.CreateClient(), (_, _) => Task.FromResult(Completion("unused")));
        await first.CreateAssistantAsync(new AssistantCreateRequest("same", "original"), CancellationToken.None);
        Task<AssistantState> turn = first.PostMessageAsync(new AssistantPostAttribute("same", "hello"), CancellationToken.None);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Task reset = second.CreateAssistantAsync(new AssistantCreateRequest("same", "reset"), CancellationToken.None);
        try
        {
            await Task.Delay(100);
            Assert.False(reset.IsCompleted);
        }
        finally { release.TrySetResult(); await Task.WhenAll(turn, reset); }
        Assert.Equal(2, store.Entities.Count);
        Assert.Equal("reset", store.Entities.Single(entity => entity.RowKey.StartsWith("msg")).GetString("Content"));

        // More than one deletion transaction still reserves room for the lease fence.
        for (int index = 2; index < 205; index++)
        {
            store.Put(new TableEntity("same", $"msg-{index:X4}"));
        }
        await second.CreateAssistantAsync(new AssistantCreateRequest("same", "large reset"), CancellationToken.None);
        Assert.Equal(2, store.Entities.Count);
        Assert.Contains(100, store.TransactionSizes);
        Assert.All(store.TransactionSizes, count => Assert.InRange(count, 1, 100));
    }

    [Fact]
    public async Task ExpiredLease_CanBeRecoveredAfterWorkerCrash()
    {
        var store = new SharedTableStore();
        var abandoned = new TableEntity("same", AssistantConversationLease.RowKey) { ["ExpiresAt"] = DateTimeOffset.UtcNow.AddMinutes(-1) };
        store.Put(abandoned);
        await using AssistantConversationLease recovered = await Acquire(store, "same");
        TableEntity active = Assert.Single(store.Entities);
        Assert.NotEqual(abandoned.ETag, active.ETag);
        Assert.True(active.GetDateTimeOffset("ExpiresAt") > DateTimeOffset.UtcNow);
    }

    [Fact]
    public async Task BusyLease_WaitHasDeadline()
    {
        var store = new SharedTableStore();
        await using AssistantConversationLease owner = await Acquire(store, "same");
        await Assert.ThrowsAsync<TimeoutException>(() => AssistantConversationLease.AcquireAsync(store.CreateClient(), "same", NullLogger.Instance,
            CancellationToken.None, waitTimeout: TimeSpan.FromMilliseconds(50)));
        Assert.Single(store.Entities);
    }

    [Fact]
    public async Task Renewal_KeepsLongTurnOwned()
    {
        var store = new SharedTableStore();
        await using AssistantConversationLease owner = await Acquire(store, "same", TimeSpan.FromMilliseconds(300));
        await Task.Delay(650);
        Assert.True(Assert.Single(store.Entities).GetDateTimeOffset("ExpiresAt") > DateTimeOffset.UtcNow);
        await Assert.ThrowsAsync<TimeoutException>(() => AssistantConversationLease.AcquireAsync(store.CreateClient(), "same", NullLogger.Instance,
            CancellationToken.None, waitTimeout: TimeSpan.FromMilliseconds(50)));
        Assert.False(owner.CancellationToken.IsCancellationRequested);
    }

    [Fact]
    public async Task LostLease_CancelsCurrentWorkAndCleanupPreservesNewOwner()
    {
        var store = new SharedTableStore();
        AssistantConversationLease owner = await Acquire(store, "same", TimeSpan.FromMilliseconds(150));
        var replacement = new TableEntity("same", AssistantConversationLease.RowKey) { ["ExpiresAt"] = DateTimeOffset.UtcNow.AddMinutes(1) };
        store.Put(replacement);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Task.Delay(Timeout.Infinite, owner.CancellationToken).WaitAsync(TimeSpan.FromSeconds(3)));
        await owner.DisposeAsync();
        Assert.Equal(replacement.ETag, Assert.Single(store.Entities).ETag);
    }

    [Fact]
    public async Task StaleOwner_CannotCommitMessagesEvenBeforeRenewalDetectsLoss()
    {
        var store = new SharedTableStore();
        await using AssistantConversationLease owner = await Acquire(store, "same");
        var replacement = new TableEntity("same", AssistantConversationLease.RowKey) { ["ExpiresAt"] = DateTimeOffset.UtcNow.AddMinutes(1) };
        store.Put(replacement);
        RequestFailedException error = await Assert.ThrowsAsync<RequestFailedException>(() => owner.SubmitTransactionAsync(new()
        {
            new(TableTransactionActionType.Add, new TableEntity("same", "msg-0001"))
        }));
        Assert.Equal(412, error.Status);
        Assert.Equal(replacement.ETag, Assert.Single(store.Entities).ETag);
    }

    [Fact]
    public async Task Commit_WaitsForInFlightRenewalWithoutCancellingItsStorageWrite()
    {
        var store = new SharedTableStore();
        var updating = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var finishUpdate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        store.AfterUpdate = async token =>
        {
            updating.TrySetResult();
            await finishUpdate.Task.WaitAsync(token);
        };
        await using AssistantConversationLease owner = await Acquire(store, "same", TimeSpan.FromSeconds(3));
        await updating.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Task commit = owner.SubmitTransactionAsync(new()
        {
            new(TableTransactionActionType.Add, new TableEntity("same", "msg-0001"))
        });
        // Let a cancelled storage response surface before simulating the server response.
        await Task.Delay(50);
        finishUpdate.SetResult();
        await commit;
        Assert.Equal("msg-0001", Assert.Single(store.Entities).RowKey);
    }

    [Fact]
    public async Task FailedCleanup_DoesNotMaskOriginalTurnError()
    {
        var store = new SharedTableStore();
        DefaultAssistantService service = CreateService(store.CreateClient(), (_, _) => throw new InvalidOperationException("original failure"));
        await service.CreateAssistantAsync(new AssistantCreateRequest("same", "instructions"), CancellationToken.None);
        store.FailDeletes = true;
        InvalidOperationException error = await Assert.ThrowsAsync<InvalidOperationException>(() => service.PostMessageAsync(new AssistantPostAttribute("same", "hello"), CancellationToken.None));
        Assert.Equal("original failure", error.Message);
    }

    static Task<AssistantConversationLease> Acquire(SharedTableStore store, string assistantId, TimeSpan? duration = null) =>
        AssistantConversationLease.AcquireAsync(store.CreateClient(), assistantId, NullLogger.Instance, CancellationToken.None, duration);

    [Theory]
    [InlineData(95, true)]
    [InlineData(96, false)]
    public async Task ToolBatch_ReservesCapacityForFinalReplyStateAndLease(int toolCount, bool fits)
    {
        var store = new SharedTableStore();
        var skills = new Mock<IAssistantSkillInvoker>();
        int invocations = 0;
        skills.Setup(invoker => invoker.InvokeAsync(It.IsAny<ChatToolCall>(), It.IsAny<CancellationToken>()))
            .Callback(() => invocations++)
            .ReturnsAsync("success");
        int modelCalls = 0;
        DefaultAssistantService service = CreateService(store.CreateClient(), (_, _) =>
        {
            if (modelCalls++ > 0) { return Task.FromResult(Completion("done")); }
            ChatToolCall[] calls = Enumerable.Range(0, toolCount).Select(index =>
                ChatToolCall.CreateFunctionToolCall("call-" + index, "write", BinaryData.FromString("{\"index\":" + index + "}"))).ToArray();
            return Task.FromResult(ClientResult.FromValue(OpenAIChatModelFactory.ChatCompletion(
                toolCalls: calls, usage: OpenAIChatModelFactory.ChatTokenUsage(1, 1, 2)),
                new Mock<System.ClientModel.Primitives.PipelineResponse>().Object));
        }, skills.Object);
        await service.CreateAssistantAsync(new AssistantCreateRequest("same", "instructions"), CancellationToken.None);
        Task<AssistantState> turn = service.PostMessageAsync(new AssistantPostAttribute("same", "do work"), CancellationToken.None);
        if (fits)
        {
            AssistantState state = await turn;
            Assert.Equal(99, state.TotalMessages);
            Assert.Equal(95, invocations);
            Assert.Equal(100, store.TransactionSizes.Last());
        }
        else
        {
            await Assert.ThrowsAsync<InvalidOperationException>(() => turn);
            Assert.Equal(0, invocations);
            Assert.Equal(2, store.Entities.Count);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CancellationDuringMutation_DoesNotStartAnotherToolOrSafeCorrection(bool offersSafeCorrection)
    {
        var store = new SharedTableStore();
        using var cancellation = new CancellationTokenSource();
        var skills = new Mock<IAssistantSkillInvoker>();
        int toolCalls = 0;
        skills.Setup(invoker => invoker.InvokeAsync(It.IsAny<ChatToolCall>(), It.IsAny<CancellationToken>()))
            .Returns((ChatToolCall _, CancellationToken _) =>
            {
                toolCalls++;
                // The first mutation ignores cancellation and returns after the caller cancels.
                cancellation.Cancel();
                return Task.FromResult<string?>(offersSafeCorrection
                    ? "{\"success\":false,\"safeAutomaticCorrection\":true,\"correctedArguments\":{\"index\":99}}"
                    : "{\"success\":true}");
            });
        int modelCalls = 0;
        DefaultAssistantService service = CreateService(store.CreateClient(), (_, _) => Task.FromResult(
            modelCalls++ == 0 ? ToolCompletion("SetFirst", "SetSecond") : Completion("done")), skills.Object);
        await service.CreateAssistantAsync(new AssistantCreateRequest("same", "instructions"), CancellationToken.None);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => service.PostMessageAsync(
            new AssistantPostAttribute("same", "do work"), cancellation.Token));

        Assert.Equal(1, toolCalls);
        Assert.Equal(1, modelCalls);
        Assert.Equal(2, store.Entities.Count);
        Assert.DoesNotContain(store.Entities, entity => entity.RowKey == AssistantConversationLease.RowKey);
    }

    [Fact]
    public async Task CancelledRead_PropagatesCancellationWithoutAnotherToolOrModelRequest()
    {
        var store = new SharedTableStore();
        using var cancellation = new CancellationTokenSource();
        var skills = new Mock<IAssistantSkillInvoker>();
        int toolCalls = 0;
        OperationCanceledException? cancelledRead = null;
        skills.Setup(invoker => invoker.InvokeAsync(It.IsAny<ChatToolCall>(), It.IsAny<CancellationToken>()))
            .Returns((ChatToolCall _, CancellationToken token) =>
            {
                toolCalls++;
                cancellation.Cancel();
                cancelledRead = new OperationCanceledException(token);
                throw cancelledRead;
            });
        int modelCalls = 0;
        DefaultAssistantService service = CreateService(store.CreateClient(), (_, _) => Task.FromResult(
            modelCalls++ == 0 ? ToolCompletion("GetFirst", "GetSecond") : Completion("done")), skills.Object);
        await service.CreateAssistantAsync(new AssistantCreateRequest("same", "instructions"), CancellationToken.None);

        OperationCanceledException error = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => service.PostMessageAsync(
            new AssistantPostAttribute("same", "read data"), cancellation.Token));

        Assert.Same(cancelledRead, error);
        Assert.Equal(1, toolCalls);
        Assert.Equal(1, modelCalls);
        Assert.Equal(2, store.Entities.Count);
    }

    [Fact]
    public async Task FunctionLoopCutoff_PersistsCompletedToolsWithoutStartingOversizedNextBatch()
    {
        var store = new SharedTableStore();
        var skills = new Mock<IAssistantSkillInvoker>();
        int toolCalls = 0;
        skills.Setup(invoker => invoker.InvokeAsync(It.IsAny<ChatToolCall>(), It.IsAny<CancellationToken>()))
            .Callback(() => toolCalls++)
            .ReturnsAsync("{\"success\":true}");
        int modelCalls = 0;
        DefaultAssistantService service = CreateService(store.CreateClient(), (_, _) =>
        {
            int batch = modelCalls++;
            return Task.FromResult(ToolCompletion(Enumerable.Range(0, 49).Select(index => $"SetBatch{batch}Item{index}").ToArray()));
        }, skills.Object);
        await service.CreateAssistantAsync(new AssistantCreateRequest("same", "instructions"), CancellationToken.None);

        AssistantState result = await service.PostMessageAsync(new AssistantPostAttribute("same", "do work"), CancellationToken.None);

        Assert.Equal(49, toolCalls);
        Assert.Equal(2, modelCalls);
        Assert.Equal(53, result.TotalMessages);
        Assert.Equal(49, store.Entities.Count(entity => entity.GetString("Role") == "Tool"));
        Assert.Equal(54, store.Entities.Count);
        Assert.DoesNotContain(store.Entities, entity => entity.RowKey == AssistantConversationLease.RowKey);
    }

    static ClientResult<ChatCompletion> ToolCompletion(params string[] functionNames) => ClientResult.FromValue(
        OpenAIChatModelFactory.ChatCompletion(
            toolCalls: functionNames.Select((name, index) => ChatToolCall.CreateFunctionToolCall(
                "call-" + index, name, BinaryData.FromString("{\"index\":" + index + "}"))),
            usage: OpenAIChatModelFactory.ChatTokenUsage(1, 1, 2)),
        new Mock<System.ClientModel.Primitives.PipelineResponse>().Object);

    internal static ClientResult<ChatCompletion> Completion(string text) => ClientResult.FromValue(
        OpenAIChatModelFactory.ChatCompletion(
            content: new ChatMessageContent(text),
            usage: OpenAIChatModelFactory.ChatTokenUsage(1, 1, 2)),
        new Mock<System.ClientModel.Primitives.PipelineResponse>().Object);

    internal static DefaultAssistantService CreateService(
        TableClient tableClient,
        Func<IEnumerable<ChatMessage>, CancellationToken, Task<ClientResult<ChatCompletion>>> complete,
        IAssistantSkillInvoker? skillInvoker = null)
    {
        var configuration = new Mock<IConfiguration>();
        var azureFactory = new Mock<AzureComponentFactory>();
        var factory = new Mock<OpenAIClientFactory>(configuration.Object, azureFactory.Object, NullLoggerFactory.Instance);
        var chat = new Mock<ChatClient>();
        chat.Setup(client => client.CompleteChatAsync(It.IsAny<IEnumerable<ChatMessage>>(), It.IsAny<ChatCompletionOptions>(), It.IsAny<CancellationToken>()))
            .Returns((IEnumerable<ChatMessage> messages, ChatCompletionOptions _, CancellationToken token) => complete(messages, token));
        var chatClients = (System.Collections.Concurrent.ConcurrentDictionary<string, (ChatClient, string, string)>)typeof(OpenAIClientFactory)
            .GetField("chatClients", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!.GetValue(factory.Object)!;
        chatClients["OpenAI"] = (chat.Object, "test", "test");
        chatClients[new AssistantPostAttribute("test", "test").AIConnectionName] = (chat.Object, "test", "test");
        var service = new DefaultAssistantService(factory.Object, azureFactory.Object, configuration.Object,
            skillInvoker ?? new Mock<IAssistantSkillInvoker>().Object, NullLoggerFactory.Instance);
        typeof(DefaultAssistantService).GetField("tableClient", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!
            .SetValue(service, tableClient);
        return service;
    }
}

// Models the shared storage service (atomic transactions and conditional writes),
// while each caller gets a separate TableClient to represent a separate worker.
internal sealed class SharedTableStore
{
    readonly object gate = new();
    Dictionary<(string Partition, string Row), TableEntity> entities = new();
    int revision;
    public IReadOnlyList<TableEntity> Entities { get { lock (this.gate) { return this.entities.Values.Select(Clone).ToArray(); } } }
    public bool FailUpdates { get; set; }
    public bool FailDeletes { get; set; }
    public Func<CancellationToken, Task>? AfterUpdate { get; set; }
    public List<int> TransactionSizes { get; } = new();

    public TableClient CreateClient()
    {
        var client = new Mock<TableClient>();
        client.Setup(c => c.CreateIfNotExistsAsync(It.IsAny<CancellationToken>())).ReturnsAsync((Response<global::Azure.Data.Tables.Models.TableItem>)null!);
        client.Setup(c => c.QueryAsync<TableEntity>(It.IsAny<string>(), null, null, It.IsAny<CancellationToken>()))
            .Returns((string filter, int? _, IEnumerable<string> _, CancellationToken token) =>
                MockAsyncPageable<TableEntity>.Create(this.Entities.Where(entity => filter.Contains("'" + entity.PartitionKey + "'"))));
        client.Setup(c => c.AddEntityAsync(It.IsAny<TableEntity>(), It.IsAny<CancellationToken>()))
            .Returns((TableEntity entity, CancellationToken token) => this.Write(entity, default, true, token));
        client.Setup(c => c.UpdateEntityAsync(It.IsAny<TableEntity>(), It.IsAny<ETag>(), It.IsAny<TableUpdateMode>(), It.IsAny<CancellationToken>()))
            .Returns(async (TableEntity entity, ETag etag, TableUpdateMode _, CancellationToken token) =>
            {
                Response response = await this.Write(entity, etag, false, token);
                if (this.AfterUpdate is not null) { await this.AfterUpdate(token); }
                return response;
            });
        client.Setup(c => c.GetEntityAsync<TableEntity>(It.IsAny<string>(), It.IsAny<string>(), null, It.IsAny<CancellationToken>()))
            .Returns((string partition, string row, IEnumerable<string> _, CancellationToken token) =>
            {
                token.ThrowIfCancellationRequested();
                lock (this.gate)
                {
                    if (!this.entities.TryGetValue((partition, row), out TableEntity? entity)) { throw new RequestFailedException(404, "Not found"); }
                    return Task.FromResult(Response.FromValue(Clone(entity), (Response)new TableResponse(entity.ETag)));
                }
            });
        client.Setup(c => c.DeleteEntityAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<ETag>(), It.IsAny<CancellationToken>()))
            .Returns((string partition, string row, ETag etag, CancellationToken token) =>
            {
                token.ThrowIfCancellationRequested();
                lock (this.gate)
                {
                    if (this.FailDeletes) { throw new RequestFailedException(503, "Unavailable"); }
                    this.CheckExisting((partition, row), etag);
                    this.entities.Remove((partition, row));
                    return Task.FromResult<Response>(new TableResponse(etag));
                }
            });
        client.Setup(c => c.SubmitTransactionAsync(It.IsAny<IEnumerable<TableTransactionAction>>(), It.IsAny<CancellationToken>()))
            .Returns((IEnumerable<TableTransactionAction> actions, CancellationToken token) =>
            {
                token.ThrowIfCancellationRequested();
                lock (this.gate)
                {
                    List<TableTransactionAction> transaction = actions.ToList();
                    this.TransactionSizes.Add(transaction.Count);
                    if (transaction.Count > 100) { throw new RequestFailedException(400, "Too many transaction actions"); }
                    var previous = this.entities;
                    this.entities = previous.ToDictionary(pair => pair.Key, pair => Clone(pair.Value));
                    var responses = new List<Response>();
                    try
                    {
                        foreach (TableTransactionAction action in transaction)
                        {
                            TableEntity entity = Convert(action.Entity);
                            var key = (entity.PartitionKey, entity.RowKey);
                            if (action.ActionType == TableTransactionActionType.Delete)
                            {
                                this.CheckExisting(key, action.ETag);
                                this.entities.Remove(key);
                            }
                            else
                            {
                                this.Write(entity, action.ETag, action.ActionType == TableTransactionActionType.Add, token).GetAwaiter().GetResult();
                            }
                            responses.Add(new TableResponse(this.entities.TryGetValue(key, out TableEntity? updated) ? updated.ETag : default));
                        }
                        return Task.FromResult(Response.FromValue<IReadOnlyList<Response>>(responses, new TableResponse(default)));
                    }
                    catch { this.entities = previous; throw; }
                }
            });
        return client.Object;
    }

    public void Put(TableEntity entity) { lock (this.gate) { entity.ETag = new ETag((++this.revision).ToString()); this.entities[(entity.PartitionKey, entity.RowKey)] = Clone(entity); } }

    Task<Response> Write(TableEntity entity, ETag etag, bool add, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        lock (this.gate)
        {
            var key = (entity.PartitionKey, entity.RowKey);
            if (add)
            {
                if (this.entities.ContainsKey(key)) { throw new RequestFailedException(409, "EntityAlreadyExists"); }
            }
            else
            {
                if (this.FailUpdates) { throw new RequestFailedException(503, "Unavailable"); }
                this.CheckExisting(key, etag);
            }
            TableEntity stored = Clone(entity);
            this.Put(stored);
            return Task.FromResult<Response>(new TableResponse(stored.ETag));
        }
    }

    void CheckExisting((string, string) key, ETag etag)
    {
        if (!this.entities.TryGetValue(key, out TableEntity? entity)) { throw new RequestFailedException(404, "Not found"); }
        if (etag != default && etag != ETag.All && etag != entity.ETag) { throw new RequestFailedException(412, $"ConditionNotMet: got {etag}, expected {entity.ETag}"); }
    }

    static TableEntity Clone(TableEntity entity) => new TableEntity(entity.PartitionKey, entity.RowKey) { ETag = entity.ETag }.CopyProperties(entity);
    static TableEntity Convert(ITableEntity entity)
    {
        if (entity is TableEntity table) { return Clone(table); }
        var result = new TableEntity(entity.PartitionKey, entity.RowKey) { ETag = entity.ETag };
        foreach (System.Reflection.PropertyInfo property in entity.GetType().GetProperties())
        {
            if (property.Name is "PartitionKey" or "RowKey" or "ETag" or "Timestamp") { continue; }
            if (property.IsDefined(typeof(System.Runtime.Serialization.IgnoreDataMemberAttribute), true)) { continue; }
            string name = property.GetCustomAttributes(typeof(System.Runtime.Serialization.DataMemberAttribute), true)
                .OfType<System.Runtime.Serialization.DataMemberAttribute>().FirstOrDefault()?.Name ?? property.Name;
            if (property.GetValue(entity) is object value) { result[name] = value; }
        }
        return result;
    }
}

internal static class TableEntityTestExtensions
{
    public static TableEntity CopyProperties(this TableEntity target, TableEntity source)
    {
        foreach (KeyValuePair<string, object> property in source) { target[property.Key] = property.Value; }
        return target;
    }
}

internal sealed class TableResponse(ETag etag) : Response
{
    string HeaderETag => "\"" + etag.ToString().Trim('"') + "\"";
    public override int Status => 204;
    public override string ReasonPhrase => "No Content";
    public override Stream? ContentStream { get; set; }
    public override string ClientRequestId { get; set; } = "test";
    public override void Dispose() { }
    protected override bool ContainsHeader(string name) => name.Equals("ETag", StringComparison.OrdinalIgnoreCase);
    protected override IEnumerable<HttpHeader> EnumerateHeaders() => new[] { new HttpHeader("ETag", this.HeaderETag) };
    protected override bool TryGetHeader(string name, out string value) { value = this.HeaderETag; return name.Equals("ETag", StringComparison.OrdinalIgnoreCase); }
    protected override bool TryGetHeaderValues(string name, out IEnumerable<string> values) { values = new[] { this.HeaderETag }; return name.Equals("ETag", StringComparison.OrdinalIgnoreCase); }
}
