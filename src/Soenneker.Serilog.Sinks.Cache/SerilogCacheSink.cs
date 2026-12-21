using Serilog.Events;
using Serilog.Formatting.Display;
using Soenneker.Extensions.Task;
using Soenneker.Extensions.ValueTask;
using Soenneker.Serilog.Sinks.Cache.Abstract;
using Soenneker.Serilog.Sinks.Cache.Dtos;
using Soenneker.Utils.ReusableStringWriter;
using System;
using System.Collections.Generic;
using System.Threading.Channels;
using System.Threading.Tasks;
using Soenneker.Atomics.ValueBools;

namespace Soenneker.Serilog.Sinks.Cache;

/// <inheritdoc cref="ISerilogCacheSink"/>
public sealed class SerilogCacheSink : ISerilogCacheSink
{
    private const string _defaultTemplate = "{Timestamp:yyyy-MM-dd HH:mm:ss.fff zzz} [{Level:u3}] {Message:lj}{NewLine}{Exception}";

    // Queue LogEvent instances directly alongside control messages to avoid a wrapper per event.
    private readonly Channel<object> _ch;

    [ThreadStatic]
    private static SerilogCacheSink? _formatting;

    private readonly Task _readerTask;
    private readonly MessageTemplateTextFormatter _fmt;
    private readonly ReusableStringWriter _sw = new();

    // Queue-backed cache (reader-only)
    private readonly Queue<string> _q;
    private readonly int? _capacity; // null => unbounded
    private readonly long? _byteBudget; // null => no byte limit
    private long _qBytes;

    // Lifecycle & toggle
    private ValueAtomicBool _disposed;
    private ValueAtomicBool _enabled = new(true);

    public int? Capacity => _capacity;
    public long? ByteBudget => _byteBudget;
    public bool IsEnabled => _enabled.Value;
    private bool IsDisposed => _disposed.Value;

    public SerilogCacheSink(int? capacity = null, long? byteBudget = null, string outputTemplate = _defaultTemplate, IFormatProvider? formatProvider = null)
    {
        if (capacity is < 0)
            throw new ArgumentOutOfRangeException(nameof(capacity));
        if (byteBudget is < 0)
            throw new ArgumentOutOfRangeException(nameof(byteBudget));

        _capacity = capacity;
        _byteBudget = byteBudget;

        _q = new Queue<string>(capacity.GetValueOrDefault() > 0 ? capacity!.Value : 4);
        _fmt = new MessageTemplateTextFormatter(outputTemplate, formatProvider);

        // Keep commands and events in one FIFO. Never evict a command awaiting a response.
        _ch = capacity is > 0 || byteBudget is > 0
            ? Channel.CreateBounded<object>(new BoundedChannelOptions(capacity is > 0 ? Math.Min(capacity.Value, 1024) : 1024)
            {
                SingleReader = true,
                FullMode = BoundedChannelFullMode.Wait
            })
            : Channel.CreateUnbounded<object>(new UnboundedChannelOptions { SingleReader = true });
        _readerTask = Task.Run(ReadLoop);
    }

    public void Emit(LogEvent logEvent)
    {
        if (!_enabled.Value || IsDisposed || ReferenceEquals(_formatting, this))
            return;

        if (_ch.Writer.TryWrite(logEvent))
            return;

        try
        {
            _ch.Writer.WriteAsync(logEvent).AsTask().GetAwaiter().GetResult();
        }
        catch (ChannelClosedException) when (IsDisposed)
        {
            // Disposal won the race with the producer.
        }
    }

    public Task<List<string>> Snapshot()
    {
        var tcs = new TaskCompletionSource<List<string>>(TaskCreationOptions.RunContinuationsAsynchronously);
        return Enqueue(new SnapshotReq(tcs), tcs);
    }

    public Task<List<string>> Drain()
    {
        var tcs = new TaskCompletionSource<List<string>>(TaskCreationOptions.RunContinuationsAsynchronously);
        return Enqueue(new DrainReq(tcs), tcs);
    }

    public Task Clear()
    {
        var tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        return Enqueue(new ClearReq(tcs), tcs);
    }

    public Task Enable()
    {
        var tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        return Enqueue(new EnableReq(tcs), tcs);
    }

    public Task Disable()
    {
        var tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        return Enqueue(new DisableReq(tcs), tcs);
    }

    private Task<T> Enqueue<T>(Msg message, TaskCompletionSource<T> completion) where T : new()
    {
        if (!IsDisposed && _ch.Writer.TryWrite(message))
            return completion.Task;

        return WaitForSpace(message, completion);
    }

    private async Task<T> WaitForSpace<T>(Msg message, TaskCompletionSource<T> completion) where T : new()
    {
        if (IsDisposed)
            return new T();

        try
        {
            await _ch.Writer.WriteAsync(message).ConfigureAwait(false);
        }
        catch (ChannelClosedException) when (IsDisposed)
        {
            return new T();
        }

        return await completion.Task.ConfigureAwait(false);
    }

    private async Task ReadLoop()
    {
        try
        {
            await ProcessMessages().ConfigureAwait(false);
        }
        catch (Exception error)
        {
            _ch.Writer.TryComplete(error);
            while (_ch.Reader.TryRead(out object? pending))
                Fail(pending, error);
            throw;
        }
    }

    private static void Fail(object message, Exception error)
    {
        switch (message)
        {
            case SnapshotReq(var snapshot): snapshot.TrySetException(error); break;
            case DrainReq(var drain): drain.TrySetException(error); break;
            case ClearReq(var clear): clear.TrySetException(error); break;
            case EnableReq(var enable): enable.TrySetException(error); break;
            case DisableReq(var disable): disable.TrySetException(error); break;
        }
    }

    private async Task ProcessMessages()
    {
        await foreach (object msg in _ch.Reader.ReadAllAsync()
                                     .ConfigureAwait(false))
        {
            switch (msg)
            {
                case LogEvent evt:
                {
                    SerilogCacheSink? previous = _formatting;
                    _formatting = this;
                    try
                    {
                        _sw.Reset();
                        _fmt.Format(evt, _sw);
                        // An oversized line evicts the whole queue, including itself.
                        if (_byteBudget is > 0 && _sw.GetStringBuilder().Length * 2L > _byteBudget.Value)
                            ClearInternal();
                        else
                            Append(_sw.Finish());
                    }
                    catch (Exception error)
                    {
                        global::Serilog.Debugging.SelfLog.WriteLine("Cache event formatting failed: {0}", error);
                    }
                    finally
                    {
                        _formatting = previous;
                    }
                    break;
                }

                case SnapshotReq(var tcs):
                    tcs.TrySetResult(GetSnapshot());
                    break;

                case DrainReq(var tcs):
                    tcs.TrySetResult(DrainInternal());
                    break;

                case ClearReq(var tcs):
                    ClearInternal();
                    tcs.TrySetResult(true);
                    break;

                case EnableReq(var tcs):
                    _enabled.Value = true;
                    tcs.TrySetResult(true);
                    break;

                case DisableReq(var tcs):
                    _enabled.Value = false;
                    tcs.TrySetResult(true);
                    break;
            }
        }
    }

    // ---- Reader-owned helpers ----

    private void Append(string line)
    {
        // Make room before enqueueing so the queue never grows past a positive capacity.
        if (_capacity is > 0 && _q.Count == _capacity.Value)
        {
            string oldest = _q.Dequeue();
            if (_byteBudget is > 0)
                _qBytes -= oldest.Length * 2L;
        }

        _q.Enqueue(line);
        if (_byteBudget is > 0)
        {
            _qBytes += line.Length * 2L;
            while (_qBytes > _byteBudget.Value)
                _qBytes -= _q.Dequeue().Length * 2L;
        }
    }

    private List<string> GetSnapshot()
    {
        var res = new List<string>(_q.Count);
        foreach (string line in _q)
            res.Add(line);
        return res;
    }

    private List<string> DrainInternal()
    {
        var result = new List<string>(_q.Count);
        while (_q.TryDequeue(out string? line))
            result.Add(line);

        _qBytes = 0;
        return result;
    }

    private void ClearInternal()
    {
        _q.Clear();
        _qBytes = 0;
    }

    /// <summary>
    /// Asynchronously releases resources used by the current instance.
    /// </summary>
    /// <returns>A task that represents the asynchronous operation.</returns>
    public async ValueTask DisposeAsync()
    {
        if (!_disposed.TrySetTrue())
            return;

        _ch.Writer.TryComplete();
        try
        {
            await _readerTask.NoSync();
        }
        finally
        {
            await _sw.DisposeAsync().NoSync();
        }
    }

    /// <summary>
    /// Releases resources used by the current instance.
    /// </summary>
    public void Dispose()
    {
        if (!_disposed.TrySetTrue())
            return;

        _ch.Writer.TryComplete();

        try
        {
            _readerTask.GetAwaiter()
                       .GetResult();
        }
        catch
        {
            /* swallow */
        }

        _sw.DisposeAsync()
           .AsTask()
           .GetAwaiter()
           .GetResult();
    }
}
