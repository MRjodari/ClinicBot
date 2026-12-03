using System.Collections.Concurrent;
using System.Threading.Channels;

namespace ClinicBot.Services;

/// <summary>
/// Queue between the webhook (which must answer Meta with a fast 200) and the bot (which takes seconds per reply).
/// - De-duplicates by WhatsApp message id: Meta can deliver the same message more than once, which used to produce
///   two replies and two appointment requests.
/// - Answers several patients in parallel (each patient's turns still run one at a time, see BotEngine).
/// - On shutdown, stops taking new work and finishes what it has, instead of dropping replies mid-way like the old
///   fire-and-forget Task.Run did. Give the host enough time: HostOptions.ShutdownTimeout in Program.cs, and
///   `docker stop -t 90` / compose `stop_grace_period: 90s` (Docker kills the container after 10 s by default).
/// Limitation: the queue and the seen-ids list are in memory, so a crash (not a clean stop) still loses queued
/// messages, and a restart forgets which ids were seen. A database-backed queue fixes both.
/// </summary>
public class WhatsAppInbox : BackgroundService
{
    private const int MaxParallel = 8;
    private static readonly TimeSpan RememberIdsFor = TimeSpan.FromHours(24);

    private readonly Channel<IncomingMessage> _queue =
        Channel.CreateBounded<IncomingMessage>(new BoundedChannelOptions(1000) { FullMode = BoundedChannelFullMode.DropWrite });
    private readonly ConcurrentDictionary<string, DateTimeOffset> _seen = new();
    private readonly ConcurrentDictionary<Task, byte> _running = new();
    private readonly SemaphoreSlim _slots = new(MaxParallel, MaxParallel);
    private readonly WhatsAppClient _wa;
    private readonly BotEngine _bot;
    private readonly ILogger<WhatsAppInbox> _log;
    private DateTimeOffset _lastPrune = DateTimeOffset.UtcNow;

    public WhatsAppInbox(WhatsAppClient wa, BotEngine bot, ILogger<WhatsAppInbox> log)
    {
        _wa = wa; _bot = bot; _log = log;
    }

    public enum EnqueueResult { Queued, Duplicate, Unavailable }

    /// <summary>Queues a message unless its id was already seen. <see cref="EnqueueResult.Unavailable"/> means the
    /// queue is full or shutting down: answer the webhook with an error so Meta re-delivers it later.</summary>
    public EnqueueResult TryEnqueue(IncomingMessage msg)
    {
        PruneSeenIds();
        if (!_seen.TryAdd(msg.MessageId, DateTimeOffset.UtcNow))
        {
            _log.LogInformation("Ignored duplicate WhatsApp message {MessageId}", msg.MessageId);
            return EnqueueResult.Duplicate;
        }
        if (_queue.Writer.TryWrite(msg)) return EnqueueResult.Queued;

        _seen.TryRemove(msg.MessageId, out _); // so Meta's re-delivery is accepted
        _log.LogWarning("WhatsApp inbox full or shutting down; asking Meta to re-deliver a message from {From}", Pii.Mask(msg.From));
        return EnqueueResult.Unavailable;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            await foreach (var msg in _queue.Reader.ReadAllAsync(stoppingToken))
                await RunMessageAsync(msg, stoppingToken);
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { }

        // Shutting down: take no new webhooks, but answer what is already queued and in progress.
        _queue.Writer.TryComplete();
        while (_queue.Reader.TryRead(out var msg))
            await RunMessageAsync(msg, CancellationToken.None);
        await Task.WhenAll(_running.Keys);
        _log.LogInformation("WhatsApp inbox drained.");
    }

    private async Task RunMessageAsync(IncomingMessage msg, CancellationToken waitToken)
    {
        await _slots.WaitAsync(waitToken);
        var task = Task.Run(async () =>
        {
            try { await ProcessAsync(msg); }
            finally { _slots.Release(); }
        });
        _running[task] = 0;
        _ = task.ContinueWith(t => _running.TryRemove(t, out _), TaskScheduler.Default);
    }

    private async Task ProcessAsync(IncomingMessage msg)
    {
        try
        {
            await _wa.MarkReadAsync(msg.MessageId);
            var reply = await _bot.HandleAsync(msg.From, msg.Text, channel: "whatsapp", CancellationToken.None,
                contactName: msg.ProfileName);
            await _wa.SendTextAsync(msg.From, reply);
        }
        catch (Exception ex)
        {
            _log.LogError(ex, "Failed to handle WhatsApp message from {From}", Pii.Mask(msg.From));
        }
    }

    private void PruneSeenIds()
    {
        var now = DateTimeOffset.UtcNow;
        if (now - _lastPrune < TimeSpan.FromMinutes(10)) return;
        _lastPrune = now;
        foreach (var (id, seenAt) in _seen)
            if (now - seenAt > RememberIdsFor) _seen.TryRemove(id, out _);
    }
}
