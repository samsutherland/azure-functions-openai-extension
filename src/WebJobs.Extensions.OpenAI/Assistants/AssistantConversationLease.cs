// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using Azure;
using Azure.Data.Tables;
using Microsoft.Extensions.Logging;

namespace Microsoft.Azure.WebJobs.Extensions.OpenAI.Assistants;

/// <summary>
/// Coordinates conversation writers across workers using a row in the assistant's partition.
/// Every conversation transaction also conditionally updates/deletes this row, fencing out
/// a worker whose lease expired and was acquired by another worker.
/// </summary>
internal sealed class AssistantConversationLease : IAsyncDisposable
{
    internal const string RowKey = "__conversation_lease";
    const string ExpiresAtProperty = "ExpiresAt";
    readonly TableClient tableClient;
    readonly TableEntity entity;
    readonly TimeSpan duration;
    readonly ILogger logger;
    readonly CancellationTokenSource stopRenewal = new();
    readonly CancellationTokenSource leaseLost = new();
    readonly CancellationTokenSource operation;
    readonly SemaphoreSlim renewalGate = new(1, 1);
    readonly Task renewal;
    bool released;

    AssistantConversationLease(TableClient tableClient, TableEntity entity, TimeSpan duration, ILogger logger, CancellationToken cancellationToken)
    {
        this.tableClient = tableClient;
        this.entity = entity;
        this.duration = duration;
        this.logger = logger;
        this.operation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, this.leaseLost.Token);
        this.renewal = this.RenewAsync();
    }

    public CancellationToken CancellationToken => this.operation.Token;

    public static async Task<AssistantConversationLease> AcquireAsync(
        TableClient tableClient,
        string assistantId,
        ILogger logger,
        CancellationToken cancellationToken,
        TimeSpan? leaseDuration = null,
        TimeSpan? waitTimeout = null)
    {
        TimeSpan duration = leaseDuration ?? TimeSpan.FromSeconds(60);
        TimeSpan timeout = waitTimeout ?? TimeSpan.FromMinutes(5);
        using CancellationTokenSource wait = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        wait.CancelAfter(timeout);
        try
        {
            while (true)
            {
                wait.Token.ThrowIfCancellationRequested();
                TableEntity entity = new(assistantId, RowKey)
                {
                    [ExpiresAtProperty] = DateTimeOffset.UtcNow.Add(duration)
                };
                try
                {
                    Response response = await tableClient.AddEntityAsync(entity, wait.Token);
                    entity.ETag = GetETag(response);
                    return new AssistantConversationLease(tableClient, entity, duration, logger, cancellationToken);
                }
                catch (RequestFailedException exception) when (exception.Status == 409)
                {
                    // An existing owner's row must never be overwritten without its exact ETag.
                }

                try
                {
                    TableEntity existing = (await tableClient.GetEntityAsync<TableEntity>(assistantId, RowKey, cancellationToken: wait.Token)).Value;
                    if (existing.GetDateTimeOffset(ExpiresAtProperty) <= DateTimeOffset.UtcNow)
                    {
                        entity[ExpiresAtProperty] = DateTimeOffset.UtcNow.Add(duration);
                        Response response = await tableClient.UpdateEntityAsync(entity, existing.ETag, TableUpdateMode.Replace, wait.Token);
                        entity.ETag = GetETag(response);
                        return new AssistantConversationLease(tableClient, entity, duration, logger, cancellationToken);
                    }
                }
                catch (RequestFailedException exception) when (exception.Status is 404 or 412)
                {
                    // The owner released/renewed it, or another waiter won the expired lease.
                }

                await Task.Delay(TimeSpan.FromMilliseconds(250), wait.Token);
            }
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new TimeoutException($"Timed out waiting for assistant '{assistantId}' to finish its current conversation turn.");
        }
    }

    /// <summary>
    /// A final commit removes the lease atomically with the messages. Intermediate reset
    /// batches renew it atomically instead, reserving one of Table Storage's 100 actions.
    /// </summary>
    public async Task SubmitTransactionAsync(List<TableTransactionAction> actions, bool release = true)
    {
        if (release)
        {
            await this.StopRenewalAsync();
        }

        await this.renewalGate.WaitAsync(this.CancellationToken);
        try
        {
            this.CancellationToken.ThrowIfCancellationRequested();
            TableEntity fence = new(this.entity.PartitionKey, RowKey)
            {
                [ExpiresAtProperty] = DateTimeOffset.UtcNow.Add(this.duration)
            };
            List<TableTransactionAction> fencedActions = new(actions)
            {
                new(release ? TableTransactionActionType.Delete : TableTransactionActionType.UpdateReplace, fence, this.entity.ETag)
            };
            Response<IReadOnlyList<Response>> response = await this.tableClient.SubmitTransactionAsync(fencedActions, this.CancellationToken);
            if (release)
            {
                this.released = true;
            }
            else
            {
                this.entity.ETag = GetETag(response.Value[response.Value.Count - 1]);
            }
        }
        finally
        {
            this.renewalGate.Release();
        }
    }

    async Task RenewAsync()
    {
        try
        {
            while (true)
            {
                await Task.Delay(TimeSpan.FromTicks(this.duration.Ticks / 3), this.stopRenewal.Token);
                await this.renewalGate.WaitAsync(this.stopRenewal.Token);
                try
                {
                    this.entity[ExpiresAtProperty] = DateTimeOffset.UtcNow.Add(this.duration);
                    // Stopping the timer must not cancel a write that may already have reached
                    // storage: its response supplies the ETag needed by the final commit.
                    using CancellationTokenSource renewTimeout = new(TimeSpan.FromTicks(this.duration.Ticks / 3));
                    Response response = await this.tableClient.UpdateEntityAsync(this.entity, this.entity.ETag, TableUpdateMode.Replace, renewTimeout.Token);
                    this.entity.ETag = GetETag(response);
                }
                finally
                {
                    this.renewalGate.Release();
                }
            }
        }
        catch (OperationCanceledException) when (this.stopRenewal.IsCancellationRequested)
        {
        }
        catch (Exception exception)
        {
            // Never retry a whole turn: skills may already have changed external state.
            this.logger.LogWarning(exception, "[{Id}] Conversation lease could not be renewed. Cancelling the current turn.", this.entity.PartitionKey);
            this.leaseLost.Cancel();
        }
    }

    async Task StopRenewalAsync()
    {
        this.stopRenewal.Cancel();
        await this.renewal;
    }

    public async ValueTask DisposeAsync()
    {
        await this.StopRenewalAsync();
        try
        {
            if (!this.released)
            {
                using CancellationTokenSource cleanup = new(TimeSpan.FromSeconds(10));
                await this.tableClient.DeleteEntityAsync(this.entity.PartitionKey, RowKey, this.entity.ETag, cleanup.Token);
            }
        }
        catch (RequestFailedException exception) when (exception.Status is 404 or 412)
        {
            // A successful commit may have lost its response, or a new owner took over.
        }
        catch (Exception exception)
        {
            // Expiry recovers an abandoned row; cleanup must not hide the turn's original error.
            this.logger.LogWarning(exception, "[{Id}] Conversation lease cleanup failed; it will expire automatically.", this.entity.PartitionKey);
        }
        finally
        {
            this.operation.Dispose();
            this.stopRenewal.Dispose();
            this.leaseLost.Dispose();
            this.renewalGate.Dispose();
        }
    }

    static ETag GetETag(Response response) => response.Headers.ETag
        ?? throw new InvalidOperationException("Table Storage did not return an ETag for the conversation lease.");
}
