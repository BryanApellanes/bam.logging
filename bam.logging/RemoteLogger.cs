using System.Diagnostics;

namespace Bam.Logging
{
    /// <summary>
    /// A <see cref="Logger"/> that forwards its events to a remote store in batches (bam.logging#3). Events wait in a
    /// bounded buffer and are sent as a <see cref="LogEventBatch"/> when a full batch is waiting or the flush interval
    /// passes. A batch that fails is sent again, with backoff and the same <see cref="LogEventBatch.BatchId"/>, until
    /// <see cref="RemoteLoggerOptions.MaxAttempts"/> is used up; then it is dropped and reported through
    /// <see cref="BatchDropped"/>.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Subclasses supply the transport in <see cref="CommitBatchAsync"/>; <see cref="BatchCommittingLogger"/> supplies it
    /// from an <see cref="ILogEventBatchCommitter"/>.
    /// </para>
    /// <para>
    /// The logger never logs into itself: a failed or dropped batch is reported through <see cref="BatchDropped"/> and
    /// <see cref="Trace"/>, never as a new event in its own buffer, so a store that is down can't feed its own failures
    /// back into the queue. <see cref="Logger.ErrorEventOccurred"/> is not used for this: it is raised only by
    /// <see cref="Logger"/> for entries added to the log, and a handler that logs back into this logger would loop.
    /// </para>
    /// <para>
    /// When the buffer is full the oldest event is dropped for the newest and counted in
    /// <see cref="DroppedBufferedEventCount"/>. Disposing sends what is still buffered, for at most
    /// <see cref="RemoteLoggerOptions.DisposeTimeout"/>. A logger still undisposed when the process exits is disposed
    /// then (bam.logging#16). When dispose gives up, everything unsent, the batch in flight included, is counted in
    /// <see cref="DroppedBufferedEventCount"/> once; an answer the store gives that batch later counts nothing more, in
    /// <see cref="SentBatchCount"/>, <see cref="DroppedBatchCount"/> or <see cref="BatchDropped"/> (bam.logging#15).
    /// </para>
    /// <para>
    /// A batch whose send was cancelled is kept whole and sent first next time, with the same
    /// <see cref="LogEventBatch.BatchId"/>, so a store that accepted it before the cancellation can recognize the resend.
    /// While it waits it counts in <see cref="BufferedEventCount"/>, and can hold the buffer up to one batch over
    /// <see cref="RemoteLoggerOptions.MaxBufferedEvents"/>.
    /// </para>
    /// </remarks>
    public abstract class RemoteLogger : Logger, IDisposable
    {
        private readonly object _bufferLock = new object();
        private readonly Queue<LogEvent> _buffer = new Queue<LogEvent>();
        private readonly SemaphoreSlim _sendGate = new SemaphoreSlim(1, 1);
        private readonly SemaphoreSlim _wake = new SemaphoreSlim(0, 1);
        private readonly CancellationTokenSource _stopWaiting = new CancellationTokenSource();
        private readonly CancellationTokenSource _stopSending = new CancellationTokenSource();
        private readonly RemoteLoggerOptions _options;
        private readonly object _sendLoopLock = new object();
        private Task? _sendLoop;
        private long _droppedBufferedEventCount;
        private long _sentBatchCount;
        private long _droppedBatchCount;
        private int _disposed;
        private int _commitsClosed;

        // Guarded by _bufferLock: the batch being sent, a cancelled batch waiting to be sent again, and whether dispose
        // gave up waiting (after which nothing is buffered again and a late cancellation counts its batch as dropped).
        private LogEventBatch? _inFlightBatch;
        private LogEventBatch? _pendingBatch;
        private bool _gaveUp;

        /// <summary>
        /// Creates the logger. Its send loop starts with the first event, so it never runs before a subclass's
        /// constructor has finished.
        /// </summary>
        /// <param name="options">The settings; null takes the defaults.</param>
        /// <exception cref="ArgumentOutOfRangeException">A setting is out of range (see <see cref="RemoteLoggerOptions.Validate"/>).</exception>
        protected RemoteLogger(RemoteLoggerOptions? options = null)
        {
            RemoteLoggerOptions resolved = options ?? new RemoteLoggerOptions();
            try
            {
                resolved.Validate();
            }
            catch
            {
                // The base constructor has already started the commit thread; don't leave it running for a logger
                // that was never built.
                StopLoggingThread();
                throw;
            }
            _options = resolved;
            // A process exit waits as long as dispose would for the buffer, up to the base class's ceiling.
            ProcessExitFlushTimeout = resolved.DisposeTimeout > MaxProcessExitFlushTimeout ? MaxProcessExitFlushTimeout : resolved.DisposeTimeout;
        }

        /// <summary>
        /// Disposes the logger when the process exits without having disposed it (bam.logging#16), so what is still
        /// buffered is sent, for at most <see cref="RemoteLoggerOptions.DisposeTimeout"/>, instead of being lost with the
        /// process. The base class's default would only hand the queue to the buffer. <see cref="Logger.ProcessExitFlushTimeout"/>
        /// follows <see cref="RemoteLoggerOptions.DisposeTimeout"/>, capped at <see cref="Logger.MaxProcessExitFlushTimeout"/>.
        /// </summary>
        protected override void OnProcessExit()
        {
            try
            {
                Dispose();
            }
            catch (Exception ex)
            {
                Trace.WriteLine($"{GetType().Name}: exception sending buffered events at process exit: {ex.Message}");
            }
        }

        /// <summary>Occurs when a batch is dropped after its last attempt failed.</summary>
        public event EventHandler<LogEventBatchDroppedEventArgs>? BatchDropped;

        /// <summary>Gets the settings in use.</summary>
        public RemoteLoggerOptions Options => _options;

        /// <summary>Gets the number of events waiting in the buffer.</summary>
        public int BufferedEventCount
        {
            get
            {
                lock (_bufferLock)
                {
                    return _buffer.Count + (_pendingBatch?.Events.Length ?? 0);
                }
            }
        }

        /// <summary>
        /// Gets the number of events dropped from the buffer: to make room for newer ones, or because dispose timed out
        /// before they could be sent.
        /// </summary>
        public long DroppedBufferedEventCount => Interlocked.Read(ref _droppedBufferedEventCount);

        /// <summary>Gets the number of batches the store accepted.</summary>
        public long SentBatchCount => Interlocked.Read(ref _sentBatchCount);

        /// <summary>Gets the number of batches dropped after their last attempt failed.</summary>
        public long DroppedBatchCount => Interlocked.Read(ref _droppedBatchCount);

        /// <summary>
        /// Sends one batch to the store. Completing normally means the store accepted it; throwing means it didn't, and
        /// the logger may send the same batch again.
        /// </summary>
        /// <param name="batch">The batch.</param>
        /// <param name="cancellationToken">Cancels the send when the logger is disposed past its timeout.</param>
        /// <returns>A task that completes when the store has accepted the batch.</returns>
        protected abstract Task CommitBatchAsync(LogEventBatch batch, CancellationToken cancellationToken);

        /// <summary>
        /// Adds the event to the buffer, dropping the oldest buffered event when the buffer is full, and wakes the send
        /// loop when a full batch is waiting. Called by <see cref="Logger"/>'s commit thread.
        /// </summary>
        /// <param name="logEvent">The event.</param>
        public override void CommitLogEvent(LogEvent logEvent)
        {
            // Closed once dispose has moved everything queued before it into the buffer.
            if (logEvent == null || Volatile.Read(ref _commitsClosed) == 1)
            {
                return;
            }

            bool batchWaiting;
            lock (_bufferLock)
            {
                if (_buffer.Count >= _options.MaxBufferedEvents)
                {
                    _buffer.Dequeue();
                    Interlocked.Increment(ref _droppedBufferedEventCount);
                }
                _buffer.Enqueue(logEvent);
                batchWaiting = _buffer.Count >= _options.BatchSize;
            }

            EnsureSendLoop();
            if (batchWaiting)
            {
                Wake();
            }
        }

        /// <summary>
        /// Sends everything logged so far: waits for the commit thread to move queued events into the buffer, then sends
        /// the buffer in batches, each with its retries.
        /// </summary>
        /// <param name="cancellationToken">Cancels the flush.</param>
        /// <returns>A task that completes when the buffer has been sent or dropped.</returns>
        public async Task FlushAsync(CancellationToken cancellationToken = default)
        {
            BlockUntilEventQueueIsEmpty();
            using (CancellationTokenSource linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _stopSending.Token))
            {
                await SendBufferedAsync(linked.Token).ConfigureAwait(false);
            }
        }

        /// <summary>
        /// Stops the send loop and sends what is still buffered, for at most
        /// <see cref="RemoteLoggerOptions.DisposeTimeout"/>, then stops the commit thread. Events logged afterwards are
        /// not sent.
        /// </summary>
        public void Dispose()
        {
            Dispose(true);
            GC.SuppressFinalize(this);
        }

        /// <summary>Releases the logger.</summary>
        /// <param name="disposing">True when called from <see cref="Dispose()"/>.</param>
        protected virtual void Dispose(bool disposing)
        {
            if (!disposing || Interlocked.Exchange(ref _disposed, 1) == 1)
            {
                return;
            }

            BlockUntilEventQueueIsEmpty();
            Volatile.Write(ref _commitsClosed, 1);
            Task? sendLoop;
            lock (_sendLoopLock)
            {
                _stopWaiting.Cancel();
                sendLoop = _sendLoop;
            }

            // The final drain runs on the thread pool and dispose waits for it at most DisposeTimeout, so neither the
            // caller's synchronization context nor a store that ignores cancellation can hold dispose past it.
            CancellationToken stopSending = _stopSending.Token;
            Task drain = Task.Run(async () =>
            {
                if (sendLoop != null)
                {
                    await sendLoop.ConfigureAwait(false);
                }
                await SendBufferedAsync(stopSending).ConfigureAwait(false);
            });

            bool finished;
            try
            {
                finished = drain.Wait(_options.DisposeTimeout);
            }
            catch (AggregateException ex)
            {
                finished = true;
                Trace.WriteLine($"{GetType().Name}: exception sending buffered events on dispose: {ex.GetBaseException().Message}");
            }

            if (!finished)
            {
                // Giving up and counting happen under the buffer lock, so a send that ends after this point finds _gaveUp
                // set: a cancelled one drops its batch instead of keeping it, and a late answer, success or failure,
                // counts nothing (Settle), so every unsent event is counted once and none is kept.
                // GiveUp comes before the Cancel so that every send that sees the cancellation already finds _gaveUp set
                // and drops its batch where it is. Swapped, a send cancelled between the two would park its batch in
                // _pendingBatch to be sent again later, and only GiveUp running next would sweep it up and count it;
                // anything added between these two lines would see a batch kept after dispose gave up.
                int unsent = GiveUp();
                _stopSending.Cancel();
                Trace.WriteLine($"{GetType().Name}: dispose timed out; {unsent} events unsent were dropped.");
            }

            StopLoggingThread();
            if (finished)
            {
                // A drain still running after the timeout keeps using these, so they're only disposed when it ended.
                _stopWaiting.Dispose();
                _stopSending.Dispose();
            }
        }

        /// <summary>Queues the event for the commit thread, unless the logger has been disposed.</summary>
        /// <param name="logEvent">The event.</param>
        protected override void QueueLogEvent(LogEvent logEvent)
        {
            // Without this, logging after dispose would start the commit thread again.
            if (Volatile.Read(ref _disposed) == 1)
            {
                return;
            }

            base.QueueLogEvent(logEvent);
        }

        /// <summary>Raises <see cref="BatchDropped"/>; a handler that throws is reported through <see cref="Trace"/>.</summary>
        /// <param name="args">The dropped batch.</param>
        protected virtual void OnBatchDropped(LogEventBatchDroppedEventArgs args)
        {
            try
            {
                BatchDropped?.Invoke(this, args);
            }
            catch (Exception ex)
            {
                Trace.WriteLine($"{GetType().Name}: a BatchDropped handler threw: {ex.Message}");
            }
        }

        private void Wake()
        {
            try
            {
                if (_wake.CurrentCount == 0)
                {
                    _wake.Release();
                }
            }
            catch (SemaphoreFullException)
            {
                // Another event woke the loop between the check and the release; one wake is enough.
            }
        }

        private void EnsureSendLoop()
        {
            if (Volatile.Read(ref _sendLoop) != null)
            {
                return;
            }

            lock (_sendLoopLock)
            {
                if (_sendLoop == null && !_stopWaiting.IsCancellationRequested)
                {
                    _sendLoop = Task.Run(SendLoopAsync);
                }
            }
        }

        // Counts everything not sent (the buffer, a waiting batch, and the batch in flight, which a store that ignores
        // cancellation may still be holding) as dropped, and stops anything being buffered again.
        private int GiveUp()
        {
            lock (_bufferLock)
            {
                _gaveUp = true;
                int count = _buffer.Count + (_pendingBatch?.Events.Length ?? 0) + (_inFlightBatch?.Events.Length ?? 0);
                _buffer.Clear();
                _pendingBatch = null;
                _inFlightBatch = null;
                Interlocked.Add(ref _droppedBufferedEventCount, count);
                return count;
            }
        }

        // Keeps a batch that was taken but not delivered, to be sent first and whole next time, unless dispose already
        // gave up and counted it.
        private void KeepCancelled(LogEventBatch batch)
        {
            lock (_bufferLock)
            {
                if (ReferenceEquals(_inFlightBatch, batch))
                {
                    _inFlightBatch = null;
                }

                if (!_gaveUp)
                {
                    _pendingBatch = batch;
                }
            }
        }

        // Ends a batch's send, sent or dropped: takes it out of flight and says whether this send may count it. False when
        // dispose gave up while the batch was in flight: GiveUp already counted its events as dropped, so a late answer,
        // success or failure, counts nothing more (bam.logging#15). Both happen under the buffer lock, so GiveUp either
        // runs first and counts the batch, or runs after and no longer finds it in flight.
        private bool Settle(LogEventBatch batch)
        {
            lock (_bufferLock)
            {
                if (ReferenceEquals(_inFlightBatch, batch))
                {
                    _inFlightBatch = null;
                }

                return !_gaveUp;
            }
        }

        private async Task SendLoopAsync()
        {
            CancellationToken stopWaiting = _stopWaiting.Token;
            while (!stopWaiting.IsCancellationRequested)
            {
                try
                {
                    await _wake.WaitAsync(_options.FlushInterval, stopWaiting).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    return;
                }

                try
                {
                    await SendBufferedAsync(_stopSending.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    return;
                }
                catch (Exception ex)
                {
                    Trace.WriteLine($"{GetType().Name}: exception in the send loop: {ex.Message}");
                }
            }
        }

        private async Task SendBufferedAsync(CancellationToken cancellationToken)
        {
            await _sendGate.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                LogEventBatch? batch = TakeBatch();
                while (batch != null)
                {
                    try
                    {
                        await SendWithRetriesAsync(batch, cancellationToken).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException)
                    {
                        KeepCancelled(batch);
                        throw;
                    }

                    batch = TakeBatch();
                }
            }
            finally
            {
                _sendGate.Release();
            }
        }

        // Takes the batch to send next, marking it in flight: a cancelled batch first, as it was, else a new batch from
        // the buffer. Null when there is nothing to send, or dispose gave up.
        private LogEventBatch? TakeBatch()
        {
            lock (_bufferLock)
            {
                if (_gaveUp)
                {
                    return null;
                }

                LogEventBatch? batch = _pendingBatch;
                _pendingBatch = null;
                if (batch == null)
                {
                    int count = Math.Min(_buffer.Count, _options.BatchSize);
                    if (count == 0)
                    {
                        return null;
                    }

                    LogEvent[] events = new LogEvent[count];
                    for (int i = 0; i < count; i++)
                    {
                        events[i] = _buffer.Dequeue();
                    }

                    batch = LogEventBatch.Create(ApplicationName, ProcessInfo.ApplicationVersion, Environment.MachineName, events);
                }

                _inFlightBatch = batch;
                return batch;
            }
        }

        private async Task SendWithRetriesAsync(LogEventBatch batch, CancellationToken cancellationToken)
        {
            TimeSpan backoff = _options.InitialBackoff;
            Exception lastException = new InvalidOperationException("The batch was never sent.");
            for (int attempt = 1; attempt <= _options.MaxAttempts; attempt++)
            {
                try
                {
                    await CommitBatchAsync(batch, cancellationToken).ConfigureAwait(false);
                    if (Settle(batch))
                    {
                        Interlocked.Increment(ref _sentBatchCount);
                    }
                    else
                    {
                        Trace.WriteLine($"{GetType().Name}: batch {batch.BatchId} was accepted after dispose gave up on it; it stays counted as dropped.");
                    }

                    return;
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    lastException = ex;
                    Trace.WriteLine($"{GetType().Name}: batch {batch.BatchId} attempt {attempt} of {_options.MaxAttempts} failed: {ex.Message}");
                }

                if (attempt < _options.MaxAttempts)
                {
                    await Task.Delay(backoff, cancellationToken).ConfigureAwait(false);
                    long doubled = Math.Min(backoff.Ticks * 2, _options.MaxBackoff.Ticks);
                    backoff = TimeSpan.FromTicks(Math.Max(doubled, 0));
                }
            }

            if (!Settle(batch))
            {
                // Dispose gave up on this batch and counted its events already; it isn't reported a second time.
                Trace.WriteLine($"{GetType().Name}: batch {batch.BatchId} failed after dispose gave up on it; it stays counted as dropped.");
                return;
            }

            Interlocked.Increment(ref _droppedBatchCount);
            OnBatchDropped(new LogEventBatchDroppedEventArgs(batch, _options.MaxAttempts, lastException));
        }
    }
}
