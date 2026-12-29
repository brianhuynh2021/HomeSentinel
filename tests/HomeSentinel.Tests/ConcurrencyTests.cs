using System.Net;
using Xunit;

public class ConcurrencyTests {
 [Fact]
 public async Task CpuGateRejectsWhenFullAndReleasesAfterFailure() {
  using var gate = new BoundedWork(1, 0, TimeSpan.FromMilliseconds(30), static () => new HashBusyException());
  var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
  var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
  var first = gate.RunCpu(() => { started.SetResult(); release.Task.GetAwaiter().GetResult(); return 1; }, CancellationToken.None);
  await started.Task;
  await Assert.ThrowsAsync<HashBusyException>(() => gate.RunCpu(() => 2, CancellationToken.None));
  release.SetResult();
  Assert.Equal(1, await first);
  await Assert.ThrowsAsync<InvalidOperationException>(() => gate.RunCpu<int>(() => throw new InvalidOperationException("hash"), CancellationToken.None));
  Assert.Equal(3, await gate.RunCpu(() => 3, CancellationToken.None));
 }

 [Fact]
 public async Task SmtpGateRejectsWithoutStartingTheSend() {
  var started = 0;
  using var gate = new BoundedWork(1, 0, TimeSpan.FromMilliseconds(20), static () => new SmtpBusyException());
  var hold = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
  var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
  var first = gate.RunAsync(async _ => { Interlocked.Increment(ref started); entered.SetResult(); await hold.Task; }, CancellationToken.None);
  await entered.Task;
  await Assert.ThrowsAsync<SmtpBusyException>(() => gate.RunAsync(_ => { Interlocked.Increment(ref started); return Task.CompletedTask; }, CancellationToken.None));
  Assert.Equal(1, Volatile.Read(ref started));
  hold.SetResult();
  await first;
 }

 [Fact]
 public async Task CancelledWaitDoesNotTakeASlot() {
  using var gate = new BoundedWork(1, 1, TimeSpan.FromSeconds(5), static () => new SmtpBusyException());
  var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
  var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
  var first = gate.RunAsync(async _ => { entered.SetResult(); await release.Task; }, CancellationToken.None);
  await entered.Task;
  using var cancel = new CancellationTokenSource(TimeSpan.FromMilliseconds(40));
  await Assert.ThrowsAnyAsync<OperationCanceledException>(() => gate.RunAsync(_ => Task.CompletedTask, cancel.Token));
  release.SetResult();
  await first;
  Assert.Equal(7, await gate.RunCpu(() => 7, CancellationToken.None));
 }

 [Fact]
 public void ConfigurationRejectsValuesOutsideTheSafeRange() {
  Assert.Throws<InvalidOperationException>(() => ConcurrencyLimits.ReadValue("9", "AUTH_HASH_MAX_CONCURRENCY", 1, 1, 4));
  Assert.Equal(1, ConcurrencyLimits.ReadValue(null, "AUTH_HASH_MAX_CONCURRENCY", 1, 1, 4));
  Assert.Equal(1, ConcurrencyLimits.ReadValue("  ", "AUTH_HASH_MAX_CONCURRENCY", 1, 1, 4));
  Assert.Equal(4, ConcurrencyLimits.ReadValue("4", "AUTH_HASH_MAX_CONCURRENCY", 1, 1, 4));
 }

 [Fact]
 public void StalePushCompletionDoesNotOwnTheNewerClaim() {
  var queue = new PushBoard();
  queue.Enqueue(41);
  var first = queue.Claim(41);
  queue.Expire(41);
  var second = queue.Claim(41);
  Assert.NotEqual(first, second);
  Assert.False(queue.Finish(41, first, deleteSubscription: true));
  Assert.True(queue.SubscriptionAlive);
  Assert.Equal(second, queue.Attempt(41));
  Assert.True(queue.Finish(41, second, deleteSubscription: true));
  Assert.False(queue.SubscriptionAlive);
  Assert.False(queue.Contains(41));
 }

 [Fact]
 public void PushFinishSqlRequiresTheClaimedAttempt() {
  Assert.Contains("attempts=@attempt", PushStore.FinishRetrySql, StringComparison.Ordinal);
  Assert.Contains("attempts=@attempt", PushStore.FinishDeleteSql, StringComparison.Ordinal);
  Assert.Contains("attempts=@attempt", PushStore.FinishGoneSql, StringComparison.Ordinal);
  Assert.Contains("guard_subscriptions", PushStore.FinishGoneSql, StringComparison.Ordinal);
  Assert.Contains("count(*)", PushStore.FinishGoneProbeSql, StringComparison.Ordinal);
  Assert.DoesNotContain("WHERE id=@sub", PushStore.FinishGoneSql, StringComparison.Ordinal);
 }

 [Fact]
 public void OfflineScanSkipsAReplicaThatJustFinishedTheSameCycle() {
  var now = new DateTimeOffset(2026, 12, 29, 3, 0, 0, TimeSpan.Zero);
  Assert.True(HomeSecurity.OfflineScanDue(null, now, 30));
  Assert.False(HomeSecurity.OfflineScanDue(now.AddSeconds(-5), now, 30));
  Assert.True(HomeSecurity.OfflineScanDue(now.AddSeconds(-28), now, 30));
 }

 [Fact]
 public void GatewayClaimsDifferentCamerasAndKeepsOneCameraOrdered() {
  var rows = new List<OutboxRow> {
   new(1, "front", false), new(2, "front", false), new(3, "gate", false)
  };
  var first = OutboxBoard.Claim(rows);
  var second = OutboxBoard.Claim(rows);
  var claimed = new[] { first, second }.OrderBy(x => x).ToArray();
  Assert.Equal(1, claimed[0]);
  Assert.Equal(3, claimed[1]);
  Assert.Null(OutboxBoard.Claim(rows));
  OutboxBoard.Publish(rows, 1);
  Assert.Equal(2, OutboxBoard.Claim(rows));
 }

 [Fact]
 public void KafkaKeyStaysTenantThenCamera() {
  Assert.Equal("local-demo:gate", HomeSecurity.PartitionKey("local-demo", "gate"));
 }

 [Fact]
 public void EnrichmentLeaseFencesASlowWorker() {
  var job = new EnrichmentBoard();
  var now = DateTimeOffset.UnixEpoch;
  Assert.True(job.Claim(now, 20, out var first));
  job.Next = now;
  Assert.True(job.Claim(now, 20, out var second));
  Assert.False(job.Complete(first, "completed"));
  Assert.Equal("pending", job.Status);
  Assert.True(job.Complete(second, "failed"));
  Assert.Equal("failed", job.Status);
  Assert.Contains("FOR UPDATE SKIP LOCKED", VehicleEnrichmentStore.ClaimSql, StringComparison.Ordinal);
  Assert.Contains("claim_version=@claim", VehicleEnrichmentStore.CompleteSql, StringComparison.Ordinal);
  Assert.Contains("claim_version=@claim", VehicleEnrichmentStore.FailureSql, StringComparison.Ordinal);
  Assert.Contains("claim_version=v.claim_version+1", VehicleEnrichmentStore.ClaimSql, StringComparison.Ordinal);
  Assert.DoesNotContain("claim_version=0", VehicleEnrichmentStore.ClaimSql, StringComparison.Ordinal);
 }

 [Fact]
 public void ManualRetryResetsAttemptsWithoutReusingTheClaimVersion() {
  var job = new EnrichmentBoard();
  var now = DateTimeOffset.UnixEpoch;
  Assert.True(job.Claim(now, 20, out var stale));
  job.Next = now;
  Assert.True(job.Claim(now, 20, out _));
  Assert.True(job.Complete(job.ClaimVersion, "failed"));
  var owned = job.ClaimVersion;
  job.Retry();
  Assert.Equal(0, job.Attempts);
  Assert.Equal(owned, job.ClaimVersion);
  Assert.Equal("pending", job.Status);
  Assert.True(job.Claim(now, 20, out var fresh));
  Assert.NotEqual(stale, fresh);
  Assert.False(job.Complete(stale, "completed"));
  Assert.Equal("pending", job.Status);
  Assert.True(job.Complete(fresh, "completed"));
  Assert.Equal("completed", job.Status);
 }

 [Fact]
 public void MailSentRequiresSmtpAcceptanceAndTheSameClaim() {
  Assert.False(MailDelivery.Finish(1, 2, MailDelivery.State.Sent, true));
  Assert.False(MailDelivery.Finish(1, 1, MailDelivery.State.Sent, false));
  Assert.True(MailDelivery.Finish(1, 1, MailDelivery.State.Sent, true));
  Assert.True(MailDelivery.Finish(1, 1, MailDelivery.State.Unknown, false));
  Assert.False(MailDelivery.Finish(1, 1, MailDelivery.State.Unknown, true));
  Assert.False(MailDelivery.MayRetry(MailDelivery.State.Unknown));
  Assert.False(MailDelivery.MayRetry(MailDelivery.State.Sent));
  Assert.True(MailDelivery.MayRetry(MailDelivery.State.Failed));
  Assert.True(MailDelivery.IsTerminal(MailDelivery.State.Expired));
 }

 [Fact]
 public void PasswordIterationsStayAtTheExistingCost() {
  Assert.Equal(600_000, PasswordHasherGate.Iterations);
 }

 sealed class PushBoard {
  readonly Dictionary<long, int> attempts = new();
  public bool SubscriptionAlive { get; private set; } = true;
  public void Enqueue(long id) => attempts[id] = 0;
  public int Claim(long id) { attempts[id]++; return attempts[id]; }
  public void Expire(long id) { }
  public int Attempt(long id) => attempts[id];
  public bool Contains(long id) => attempts.ContainsKey(id);
  public bool Finish(long id, int claimed, bool deleteSubscription) {
   if (!attempts.TryGetValue(id, out var current) || current != claimed) return false;
   attempts.Remove(id);
   if (deleteSubscription) SubscriptionAlive = false;
   return true;
  }
 }

 sealed record OutboxRow(long Seq, string Camera, bool Locked);

 static class OutboxBoard {
  public static long? Claim(List<OutboxRow> rows) {
   foreach (var row in rows.OrderBy(x => x.Seq)) {
    if (row.Locked) continue;
    if (rows.Any(earlier => earlier.Camera == row.Camera && earlier.Seq < row.Seq)) continue;
    var index = rows.FindIndex(x => x.Seq == row.Seq);
    rows[index] = row with { Locked = true };
    return row.Seq;
   }
   return null;
  }
  public static void Publish(List<OutboxRow> rows, long seq) => rows.RemoveAll(x => x.Seq == seq);
 }

 sealed class EnrichmentBoard {
  public int Attempts;
  public long ClaimVersion;
  public DateTimeOffset Next = DateTimeOffset.MinValue;
  public string Status = "pending";
  public bool Claim(DateTimeOffset now, int leaseSeconds, out long claimed) {
   claimed = 0;
   if (Status != "pending" || Next > now) return false;
   Attempts++;
   ClaimVersion++;
   claimed = ClaimVersion;
   Next = now.AddSeconds(leaseSeconds);
   return true;
  }
  public void Retry() {
   if (Status != "failed") return;
   Attempts = 0;
   Status = "pending";
   Next = DateTimeOffset.MinValue;
  }
  public bool Complete(long claimed, string status) {
   if (Status != "pending" || ClaimVersion != claimed) return false;
   Status = status;
   return true;
  }
 }
}
