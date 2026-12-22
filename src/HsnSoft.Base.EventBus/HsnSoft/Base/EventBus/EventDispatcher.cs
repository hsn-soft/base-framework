using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using HsnSoft.Base.Domain.Entities.Events;
using HsnSoft.Base.EventBus.Inbox;
using HsnSoft.Base.Logging;
using HsnSoft.Base.Logging.Masking;
using HsnSoft.Base.Security;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace HsnSoft.Base.EventBus;

/// <summary>The broker-independent half of consuming: find the handler, run it in its own scope, retry on failure, log how it went.</summary>
public interface IEventDispatcher
{
    /// <summary>
    /// Runs the handler of <paramref name="trimmedEventName"/> with an already deserialized envelope. A handler that cannot be resolved
    /// from the container, and a handler that still fails after all attempts, throw: the broker project reports the failure (see
    /// <see cref="FailedEto"/>) so the message is never lost.
    /// </summary>
    /// <param name="trimmedEventName">The event name without prefix and suffix (e.g. "OrderPlaced").</param>
    /// <param name="eventType">The type of the message inside the envelope.</param>
    /// <param name="messageEnvelope">A <c>MessageEnvelope&lt;eventType&gt;</c>.</param>
    /// <param name="cancellationToken">Cancels the handler.</param>
    Task DispatchAsync(string trimmedEventName, Type eventType, object messageEnvelope, CancellationToken cancellationToken = default);
}

/// <summary>How many times the handler that failed was run (the attempts of the last handler), for the log that ends the handling.</summary>
internal sealed class AttemptCounter
{
    public int Count { get; set; }
}

public sealed partial class EventDispatcher(
    IServiceScopeFactory scopeFactory,
    IEventBusSubscriptionManager subscriptions,
    IOptions<EventBusOptions> options,
    ILogger<EventDispatcher> logger,
    ILogMasker? masker = null,
    InboxEnabled? inbox = null,
    IEnumerable<IEventHandlingObserver>? observers = null) : IEventDispatcher
{
    /// <summary>Set in the <c>Data</c> of an exception whose Error the dispatcher has logged already (<c>CONSUME_EVENT_ERROR</c>).</summary>
    public const string ErrorLoggedKey = "HsnSoft.Base.EventBus.ErrorLogged";

    private static readonly string[] s_clientHeaders = ["ClientChannel", "ClientVersion", "ClientLat", "ClientLong"];

    private static readonly Dictionary<string, object> s_consumeEnd = new() { [LogFields.LogType] = LogTypes.ConsumeEnd };

    private static readonly ConcurrentDictionary<Type, Func<object, object, CancellationToken, Task>> s_invokers = new();

    private readonly IServiceScopeFactory _scopeFactory = scopeFactory;
    private readonly IEventBusSubscriptionManager _subscriptions = subscriptions;
    private readonly EventBusOptions _options = options.Value;
    private readonly ILogger<EventDispatcher> _logger = logger;
    private readonly ILogMasker? _masker = masker;
    private readonly bool _inbox = inbox is not null;
    private readonly IEventHandlingObserver[] _observers = [.. observers ?? []];

    // the places of the handlers of the whole service (EventBusOptions.MaxConcurrentHandlers); null: no limit
    private readonly SemaphoreSlim? _places = options.Value.MaxConcurrentHandlers > 0 ? new SemaphoreSlim(options.Value.MaxConcurrentHandlers, options.Value.MaxConcurrentHandlers) : null;

    public async Task DispatchAsync(string trimmedEventName, Type eventType, object messageEnvelope, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(trimmedEventName);
        ArgumentNullException.ThrowIfNull(eventType);
        ArgumentNullException.ThrowIfNull(messageEnvelope);

        if (_places is null)
        {
            await DispatchCoreAsync(trimmedEventName, eventType, messageEnvelope, cancellationToken).ConfigureAwait(false);
            return;
        }

        // waits for a place without holding a thread; a stop (the token) ends the wait
        await _places.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await DispatchCoreAsync(trimmedEventName, eventType, messageEnvelope, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _places.Release();
        }
    }

    private async Task DispatchCoreAsync(string trimmedEventName, Type eventType, object messageEnvelope, CancellationToken cancellationToken)
    {

        ParentMessageEnvelope envelope = (ParentMessageEnvelope)messageEnvelope;
        string scopeId = LogFields.NewId();
        string to = trimmedEventName.ToLowerInvariant();
        string from = (envelope.GetHeader(ParentMessageEnvelope.FlowHeader) ?? envelope.Producer ?? "unknown").ToLowerInvariant();

        // every log of the handling carries these: the application logs of the handler too
        Dictionary<string, object?> scopeValues = new()
        {
            [LogFields.CorrelationId] = envelope.CorrelationId,
            [LogFields.ScopeId] = scopeId,
            ["MessageId"] = envelope.MessageId,
            ["ParentMessageId"] = (messageEnvelope as IHasParentMessageId)?.ParentMessageId,
            ["EventName"] = trimmedEventName,
            ["Producer"] = envelope.Producer,
            ["HopLevel"] = envelope.HopLevel,
        };
        // who caused it: the caller of the chain, then what a product adds as headers (IEventHeaderProvider)
        if (envelope.UserId is not null)
        {
            scopeValues["UserId"] = envelope.UserId;
        }

        if (envelope.UserRoles is { Count: > 0 })
        {
            scopeValues["UserRoles"] = LogFields.Text(string.Join(',', envelope.UserRoles), 256);
        }

        foreach (string header in s_clientHeaders)
        {
            if (envelope.GetHeader(header) is { Length: > 0 } value)
            {
                scopeValues[header] = LogFields.Text(value, 256);
            }
        }

        if (LogFields.IsTraceId(envelope.CorrelationId))
        {
            // a chain that started as a W3C trace keeps its TraceId across the messages, where no header carries it
            scopeValues["TraceId"] = envelope.CorrelationId;
        }

        using IDisposable? logScope = _logger.BeginScope(scopeValues);
        // what the handler publishes is caused by this step and comes from it
        using IDisposable flow = LogFlow.Begin(envelope.CorrelationId, scopeId, to);
        IReadOnlyList<IntegrationEventHandlerInfo> handlers = [.. _subscriptions.GetHandlersForEvent(trimmedEventName)];
        string handlerNames = string.Join(", ", handlers.Select(handler => handler.HandlerType.Name));
        Stopwatch watch = Stopwatch.StartNew();

        using (_logger.BeginScope(ConsumeStartFields(messageEnvelope)))
        {
            LogStarted(_logger, from, to);
        }

        // a service with an inbox handles a message once: a delivery of one that was handled (or is being handled) is left alone
        if (_inbox && !await TryStartInboxAsync(trimmedEventName, envelope, from, to, cancellationToken).ConfigureAwait(false))
        {
            return;
        }

        // the observers of the whole handling (a place of a concurrency limit that the message carries is kept alive and given back): they begin here, after the inbox let the message in, and are told how it ended
        EventHandlingOutcome? outcome = null;
        IAsyncDisposable[] companions = await StartObserversAsync(envelope, cancellationToken).ConfigureAwait(false);
        try
        {
            outcome = await HandleAsync(trimmedEventName, eventType, messageEnvelope, envelope, handlers, handlerNames, from, to, watch, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            outcome = EventHandlingOutcome.Failed;
            throw;
        }
        finally
        {
            // a shutdown (the token) has no outcome: the message comes back, and what keeps the handling company stops with it
            foreach (IAsyncDisposable companion in companions)
            {
                await companion.DisposeAsync().ConfigureAwait(false);
            }

            if (outcome is { } ended)
            {
                await EndObserversAsync(envelope, ended).ConfigureAwait(false);
            }
        }
    }

    private async Task<EventHandlingOutcome> HandleAsync(
        string trimmedEventName,
        Type eventType,
        object messageEnvelope,
        ParentMessageEnvelope envelope,
        IReadOnlyList<IntegrationEventHandlerInfo> handlers,
        string handlerNames,
        string from,
        string to,
        Stopwatch watch,
        CancellationToken cancellationToken)
    {
        AttemptCounter attempts = new();
        try
        {
            foreach (IntegrationEventHandlerInfo handler in handlers)
            {
                await RunHandlerAsync(handler, trimmedEventName, eventType, envelope, messageEnvelope, attempts, cancellationToken).ConfigureAwait(false);
            }
        }
        catch (Exception exception) when (exception is not OperationCanceledException && KnownExceptions.IsKnown(exception))
        {
            // the message asked for something the application says no to (a rule, a missing value): that is how it is handled, not a failure.
            // It ends here as a Warning and is not retried, not reported to the error client; the message is done.
            Dictionary<string, object?> end = new()
            {
                [LogFields.LogType] = LogTypes.ConsumeEnd,
                ["ErrorCode"] = (exception as BusinessException)?.ErrorCode,
            };
            ExceptionLogFields.AddTo(end, exception);
            using (_logger.BeginScope(end))
            {
                LogRejected(_logger, from, to, handlerNames, watch.ElapsedMilliseconds, exception.Message);
            }

            await EndInboxAsync(envelope, error: null, cancellationToken).ConfigureAwait(false);
            return EventHandlingOutcome.Rejected;
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            // a handling cut short by a shutdown has no end log on purpose: its start log without an end is how an interrupted message is found
            Dictionary<string, object?> failed = new() { [LogFields.LogType] = LogTypes.ConsumeEnd, ["Attempts"] = attempts.Count };
            ExceptionLogFields.AddTo(failed, exception);
            using (_logger.BeginScope(failed))
            {
                LogFailed(_logger, exception, from, to, handlerNames, watch.ElapsedMilliseconds);
            }

            // the broker project reports the failure to the error client; the Error is already written, it must not be written twice
            exception.Data[ErrorLoggedKey] = true;
            await EndInboxAsync(envelope, exception.Message, cancellationToken).ConfigureAwait(false);
            throw;
        }

        await EndInboxAsync(envelope, error: null, cancellationToken).ConfigureAwait(false);
        using (_logger.BeginScope(s_consumeEnd))
        {
            LogHandled(_logger, from, to, handlerNames, watch.ElapsedMilliseconds);
        }

        return EventHandlingOutcome.Handled;
    }

    // an observer that fails never fails the handling: it is logged
    private async Task<IAsyncDisposable[]> StartObserversAsync(ParentMessageEnvelope envelope, CancellationToken cancellationToken)
    {
        if (_observers.Length == 0)
        {
            return [];
        }

        List<IAsyncDisposable> companions = [];
        foreach (IEventHandlingObserver observer in _observers)
        {
            try
            {
                if (await observer.StartedAsync(envelope, cancellationToken).ConfigureAwait(false) is { } companion)
                {
                    companions.Add(companion);
                }
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                LogObserverFailed(_logger, exception, observer.GetType().Name, "started");
            }
        }

        return [.. companions];
    }

    // the end is told even when the host is stopping (the work is done, whatever the token says), so a place is not kept for a message that is finished
    private async Task EndObserversAsync(ParentMessageEnvelope envelope, EventHandlingOutcome outcome)
    {
        foreach (IEventHandlingObserver observer in _observers)
        {
            try
            {
                await observer.EndedAsync(envelope, outcome, CancellationToken.None).ConfigureAwait(false);
            }
            catch (Exception exception)
            {
                LogObserverFailed(_logger, exception, observer.GetType().Name, "ended");
            }
        }
    }

    // false when the message is not to be handled: it was handled before, or it failed too often; throws when another handling holds it (the delivery must come back)
    private async Task<bool> TryStartInboxAsync(string eventName, ParentMessageEnvelope envelope, string from, string to, CancellationToken cancellationToken)
    {
        AsyncServiceScope scope = _scopeFactory.CreateAsyncScope();
        await using (scope.ConfigureAwait(false))
        {
            InboxStart start = await scope.ServiceProvider.GetRequiredService<IInboxStore>().TryStartAsync(envelope.MessageId, eventName, envelope.CorrelationId, cancellationToken).ConfigureAwait(false);
            switch (start)
            {
                case InboxStart.Started:
                    return true;
                case InboxStart.AlreadyHandled:
                    LogInboxAlreadyHandled(_logger, from, to);
                    break;
                case InboxStart.InProgress:
                    // not acknowledged: the handling that holds the message may have crashed, and its lease has to run out before this delivery can take it
                    LogInboxInProgress(_logger, from, to);
                    throw new MessageInProgressException();
                default:
                    LogInboxRetryLimit(_logger, from, to);
                    break;
            }

            return false;
        }
    }

    // the handling ended: handled (or the application said no) when there is no error, failed with it otherwise; a handling cut short by a shutdown never gets here and stays Started until its lease runs out
    private async Task EndInboxAsync(ParentMessageEnvelope envelope, string? error, CancellationToken cancellationToken)
    {
        if (!_inbox)
        {
            return;
        }

        AsyncServiceScope scope = _scopeFactory.CreateAsyncScope();
        await using (scope.ConfigureAwait(false))
        {
            IInboxStore store = scope.ServiceProvider.GetRequiredService<IInboxStore>();
            await (error is null ? store.CompleteAsync(envelope.MessageId, cancellationToken) : store.FailAsync(envelope.MessageId, error, cancellationToken)).ConfigureAwait(false);
        }
    }

    // the message the handling starts with, with what is sensitive in it hidden by what its classes say
    private Dictionary<string, object?> ConsumeStartFields(object messageEnvelope)
    {
        Dictionary<string, object?> fields = new() { [LogFields.LogType] = LogTypes.ConsumeStart };
        if (_options.LogConsumedMessage && _masker is not null)
        {
            fields["MessageBody"] = LogFields.Text(_masker.MaskText(EventSerializer.ToJson(messageEnvelope), messageEnvelope.GetType()), _options.MaxLoggedMessageLength);
        }

        return fields;
    }

    private async Task RunHandlerAsync(
        IntegrationEventHandlerInfo handler,
        string eventName,
        Type eventType,
        ParentMessageEnvelope envelope,
        object messageEnvelope,
        AttemptCounter attempts,
        CancellationToken cancellationToken)
    {
        int maxAttempts = Math.Max(1, _options.MaxHandlerAttempts);

        int attempt = 0;
        while (true)
        {
            attempt++;
            attempts.Count = attempt;
            try
            {
                AsyncServiceScope scope = _scopeFactory.CreateAsyncScope();
                await using (scope.ConfigureAwait(false))
                {
                    object instance = scope.ServiceProvider.GetService(handler.HandlerType)
                                      ?? throw new HandlerNotResolvedException(handler.HandlerType, eventName);

                    // do not run the handler on the thread that delivered the message
                    await Task.Yield();

                    // the handler runs as the caller of the chain (the user of whoever started it), so the audit fields work as in a request; what a package adds (the tenant) is opened by its IEventHandlerScope
                    List<IDisposable> opened = [];
                    try
                    {
                        foreach (IEventHandlerScope handlerScope in scope.ServiceProvider.GetServices<IEventHandlerScope>())
                        {
                            opened.Add(handlerScope.Begin(envelope));
                        }

                        using (EventContext.Use(envelope))
                        using (ActingUser.Use(envelope.HasCaller ? new UserContext(envelope.UserId, envelope.UserName, envelope.UserRoles ?? []) : null))
                        {
                            await s_invokers.GetOrAdd(eventType, CreateInvoker)(instance, messageEnvelope, cancellationToken).ConfigureAwait(false);
                        }
                    }
                    finally
                    {
                        for (int index = opened.Count - 1; index >= 0; index--)
                        {
                            opened[index].Dispose();
                        }
                    }
                }

                return;
            }
            catch (Exception exception) when (attempt < maxAttempts && exception is not (OperationCanceledException or HandlerNotResolvedException) && !KnownExceptions.IsKnown(exception))
            {
                Dictionary<string, object?> retried = [];
                ExceptionLogFields.AddTo(retried, exception);
                using (_logger.BeginScope(retried))
                {
                    LogAttemptFailed(_logger, exception, handler.HandlerType.Name, eventName, attempt, maxAttempts);
                }

                await Task.Delay(_options.RetryDelay * attempt, cancellationToken).ConfigureAwait(false);
            }
        }
    }

    [SuppressMessage("Major Code Smell", "S3011", Justification = "Invoke<TEvent> is the own private generic method of this class; it is closed over the event type by reflection, and it is not reachable from outside.")]
    private static Func<object, object, CancellationToken, Task> CreateInvoker(Type eventType)
        => typeof(EventDispatcher)
            .GetMethod(nameof(Invoke), BindingFlags.NonPublic | BindingFlags.Static)!
            .MakeGenericMethod(eventType)
            .CreateDelegate<Func<object, object, CancellationToken, Task>>();

    private static Task Invoke<TEvent>(object handler, object envelope, CancellationToken cancellationToken)
        where TEvent : IIntegrationEventMessage
        => ((IIntegrationEventHandler<TEvent>)handler).HandleAsync((MessageEnvelope<TEvent>)envelope, cancellationToken);

    [LoggerMessage(EventId = 2000, EventName = "CONSUME_EVENT_START", Level = LogLevel.Information, Message = "{From} -> {To}: started")]
    private static partial void LogStarted(ILogger logger, string from, string to);

    [LoggerMessage(EventId = 2001, EventName = "CONSUME_EVENT_SUCCESS", Level = LogLevel.Information, Message = "{From} -> {To}: handled by {Handler} in {ElapsedMs} ms")]
    private static partial void LogHandled(ILogger logger, string from, string to, string handler, long elapsedMs);

    [LoggerMessage(EventId = 2002, EventName = "CONSUME_EVENT_ERROR", Level = LogLevel.Error, Message = "{From} -> {To}: {Handler} failed after {ElapsedMs} ms")]
    private static partial void LogFailed(ILogger logger, Exception exception, string from, string to, string handler, long elapsedMs);

    [LoggerMessage(EventId = 2004, EventName = "CONSUME_EVENT_REJECTED", Level = LogLevel.Warning, Message = "{From} -> {To}: {Handler} rejected the message after {ElapsedMs} ms: {Reason}")]
    private static partial void LogRejected(ILogger logger, string from, string to, string handler, long elapsedMs, string reason);

    [LoggerMessage(EventId = 2005, EventName = "CONSUME_EVENT_INBOX_ALREADY_HANDLED", Level = LogLevel.Information, Message = "{From} -> {To}: the message was handled before, it is left alone")]
    private static partial void LogInboxAlreadyHandled(ILogger logger, string from, string to);

    [LoggerMessage(EventId = 2006, EventName = "CONSUME_EVENT_INBOX_IN_PROGRESS", Level = LogLevel.Warning, Message = "{From} -> {To}: another handling holds the message and its lease has not run out, this delivery is put back and tried again later")]
    private static partial void LogInboxInProgress(ILogger logger, string from, string to);

    [LoggerMessage(EventId = 2007, EventName = "CONSUME_EVENT_INBOX_RETRY_LIMIT", Level = LogLevel.Warning, Message = "{From} -> {To}: the message failed more often than the inbox allows, this delivery is left alone (the error queue was told when it last failed)")]
    private static partial void LogInboxRetryLimit(ILogger logger, string from, string to);

    [LoggerMessage(EventId = 2008, EventName = "CONSUME_EVENT_OBSERVER_ERROR", Level = LogLevel.Error, Message = "The observer {Observer} failed when the handling {Moment}: the handling goes on")]
    private static partial void LogObserverFailed(ILogger logger, Exception exception, string observer, string moment);

    [LoggerMessage(EventId = 2003, EventName = "CONSUME_EVENT_RETRY", Level = LogLevel.Warning, Message = "{Handler} failed on {EventName}, attempt {Attempt}/{Max}")]
    private static partial void LogAttemptFailed(ILogger logger, Exception exception, string handler, string eventName, int attempt, int max);

    /// <summary>The container cannot create the handler: a problem of the service, not of the message, so it is not retried.</summary>
    private sealed class HandlerNotResolvedException(Type handlerType, string eventName)
        : InvalidOperationException($"No handler resolved for {handlerType.FullName} (event: {eventName}).");
}
