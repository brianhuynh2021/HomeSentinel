using System.Diagnostics;

// Process-local limits. A SemaphoreSlim does not coordinate other replicas.
sealed class BoundedWork : IDisposable {
 readonly SemaphoreSlim slots;
 readonly int capacity;
 readonly TimeSpan wait;
 readonly Func<Exception> reject;
 readonly Action onReject;
 readonly Action<TimeSpan> onWait;
 readonly Action<int> onActive;
 int waiting;
 public BoundedWork(int concurrency, int queueLimit, TimeSpan wait, Func<Exception> reject, Action? onReject = null, Action<TimeSpan>? onWait = null, Action<int>? onActive = null) {
  if (concurrency < 1 || queueLimit < 0 || wait < TimeSpan.Zero) throw new ArgumentOutOfRangeException(nameof(concurrency));
  slots = new SemaphoreSlim(concurrency, concurrency);
  capacity = concurrency + queueLimit;
  this.wait = wait;
  this.reject = reject;
  this.onReject = onReject ?? delegate { };
  this.onWait = onWait ?? delegate { };
  this.onActive = onActive ?? delegate { };
 }
 public async Task RunAsync(Func<CancellationToken, Task> work, CancellationToken stop) {
  var hold = await Enter(stop);
  try { await work(stop); }
  finally { hold(); }
 }
 public async Task<T> RunCpu<T>(Func<T> work, CancellationToken stop) {
  var hold = await Enter(stop);
  try { return await Task.Run(work, stop); }
  finally { hold(); }
 }
 async Task<Action> Enter(CancellationToken stop) {
  if (Interlocked.Increment(ref waiting) > capacity) {
   Interlocked.Decrement(ref waiting);
   onReject();
   throw reject();
  }
  var acquired = false;
  try {
   var started = Stopwatch.GetTimestamp();
   acquired = await slots.WaitAsync(wait, stop);
   onWait(Stopwatch.GetElapsedTime(started));
   if (!acquired) {
    onReject();
    throw reject();
   }
   onActive(1);
   return () => {
    onActive(-1);
    slots.Release();
    Interlocked.Decrement(ref waiting);
   };
  } catch {
   if (acquired) slots.Release();
   Interlocked.Decrement(ref waiting);
   throw;
  }
 }
 public void Dispose() => slots.Dispose();
}

sealed class HashBusyException : Exception;

sealed class SmtpBusyException : Exception;

static class ConcurrencyLimits {
 public static int Read(string name, int fallback, int min, int max) =>
  ReadValue(Environment.GetEnvironmentVariable(name), name, fallback, min, max);
 public static int ReadValue(string? raw, string name, int fallback, int min, int max) {
  if (string.IsNullOrWhiteSpace(raw)) return fallback;
  if (!int.TryParse(raw, System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out var value) || value < min || value > max)
   throw new InvalidOperationException($"{name} must be an integer from {min} to {max}.");
  return value;
 }
}

// PBKDF2 is CPU-bound. The gate caps concurrent hashes so a login burst cannot occupy the whole ThreadPool.
static class PasswordHasherGate {
 public const int Iterations = 600_000;
 static readonly Lazy<BoundedWork> gate = new(Create, LazyThreadSafetyMode.ExecutionAndPublication);
 public static BoundedWork Shared => gate.Value;
 public static BoundedWork Create() {
  var concurrency = ConcurrencyLimits.Read("AUTH_HASH_MAX_CONCURRENCY", 1, 1, 4);
  var queue = ConcurrencyLimits.Read("AUTH_HASH_QUEUE_LIMIT", 8, 0, 64);
  var waitMs = ConcurrencyLimits.Read("AUTH_HASH_QUEUE_WAIT_MS", 2000, 0, 10000);
  return new BoundedWork(concurrency, queue, TimeSpan.FromMilliseconds(waitMs), static () => new HashBusyException(), Observability.AuthHashRejected, Observability.AuthHashQueueWait, Observability.AuthHashActive);
 }
}

// One SmtpClient per send. The permit only limits how many sends this process starts.
static class SmtpDeliveryGate {
 const int SmtpTimeoutMs = 15_000;
 const int ReservationMs = 20_000;
 static readonly Lazy<BoundedWork> gate = new(Create, LazyThreadSafetyMode.ExecutionAndPublication);
 public static BoundedWork Shared => gate.Value;
 public static BoundedWork Create() {
  var concurrency = ConcurrencyLimits.Read("SMTP_MAX_CONCURRENCY", 2, 1, 4);
  var queue = ConcurrencyLimits.Read("SMTP_QUEUE_CAPACITY", 4, 0, 32);
  var waitMs = ConcurrencyLimits.Read("SMTP_QUEUE_WAIT_MS", 2000, 0, 4000);
  // The Redis "sending" key lives 20s. Waiting plus the SMTP timeout must end before that key expires.
  if (waitMs + SmtpTimeoutMs >= ReservationMs)
   throw new InvalidOperationException("SMTP_QUEUE_WAIT_MS plus the 15 second SMTP timeout must stay below the 20 second sending reservation.");
  return new BoundedWork(concurrency, queue, TimeSpan.FromMilliseconds(waitMs), static () => new SmtpBusyException(), Observability.SmtpRejected, Observability.SmtpQueueWait, Observability.SmtpInFlight);
 }
}

// Delivery state rules for a future durable mail queue. The queue itself stays off:
// recovering a photo email after restart would require storing the JPEG, which is not approved.
static class MailDelivery {
 internal enum State { Pending, Sending, Sent, Failed, Unknown, Expired }
 internal static bool MayRetry(State state) => state is State.Pending or State.Failed;
 internal static bool IsTerminal(State state) => state is State.Sent or State.Unknown or State.Expired;
 internal static bool AllowsSent(bool smtpAccepted) => smtpAccepted;
 internal static bool Finish(int claimedAttempt, int currentAttempt, State next, bool smtpAccepted) {
  if (claimedAttempt != currentAttempt || claimedAttempt < 1) return false;
  if (next == State.Sent && !smtpAccepted) return false;
  if (next == State.Unknown && smtpAccepted) return false;
  return next is State.Sent or State.Failed or State.Unknown or State.Expired;
 }
}
