using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text.Json;
using HomeSentinel.Lite;
using HomeSentinel.Lite.Tests;
using Xunit;

public class LiteConcurrencyTests {
 [Fact]
 public void ConcurrentAlertsCommitOnATemporaryDatabase() {
  var path = Path.Combine(Path.GetTempPath(), "hs-lite-concurrency-" + Guid.NewGuid().ToString("N") + ".db");
  using var store = new LiteStore(path);
  store.SeedOwner("demo", "local-demo-change-me");
  var gate = new Barrier(8);
  var errors = new List<Exception>();
  var threads = Enumerable.Range(0, 8).Select(i => new Thread(() => {
   try {
    gate.SignalAndWait();
    store.AddAlert("local-demo", "front", "motion", "synthetic " + i);
   } catch (Exception ex) { lock (errors) errors.Add(ex); }
  })).ToArray();
  foreach (var thread in threads) thread.Start();
  foreach (var thread in threads) thread.Join();
  Assert.Empty(errors);
  Assert.Equal(8, store.Alerts("local-demo").Count);
 }

 [Fact]
 public async Task UnknownLoginStillVerifiesAndWrongPasswordDoesNotSignIn() {
  var path = Path.Combine(Path.GetTempPath(), "hs-lite-login-" + Guid.NewGuid().ToString("N") + ".db");
  using var store = new LiteStore(path);
  store.SeedOwner("demo", "local-demo-change-me");
  Assert.Null(await store.LoginAsync("missing-user", "local-demo-change-me"));
  Assert.Null(await store.LoginAsync("demo", "not-the-password"));
  Assert.Equal("demo", (await store.LoginAsync("demo", "local-demo-change-me"))!.Username);
 }

 [Fact]
 public async Task HashGateWaitsWithoutBlockingAndRejectsWhenTheQueueIsFull()
 {
  using var full = new AsyncGate(1, 0, TimeSpan.FromMilliseconds(40));
  var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
  var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
  var first = Task.Run(async () =>
  {
   await full.EnterAsync(CancellationToken.None);
   started.SetResult();
   await release.Task;
   full.Exit();
  });
  await started.Task;
  await Assert.ThrowsAsync<LiteBusyException>(() => full.EnterAsync(CancellationToken.None));
  release.SetResult();
  await first;

  using var queued = new AsyncGate(1, 1, TimeSpan.FromSeconds(5));
  var held = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
  var letGo = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
  var owner = Task.Run(async () =>
  {
   await queued.EnterAsync(CancellationToken.None);
   held.SetResult();
   await letGo.Task;
   queued.Exit();
  });
  await held.Task;
  using var cancel = new CancellationTokenSource(TimeSpan.FromMilliseconds(40));
  await Assert.ThrowsAnyAsync<OperationCanceledException>(() => queued.EnterAsync(cancel.Token));
  letGo.SetResult();
  await owner;
  await queued.EnterAsync(CancellationToken.None);
  queued.Exit();
 }

 [Fact]
 public async Task FullSmtpSlotDoesNotTakeTheCameraCooldown()
 {
  var memory = new MemoryGate();
  using var smtp = new AsyncGate(1, 0, TimeSpan.FromMilliseconds(30));
  await smtp.EnterAsync(CancellationToken.None);
  var reserved = false;
  await Assert.ThrowsAsync<LiteBusyException>(async () =>
  {
   await smtp.EnterAsync(CancellationToken.None);
   reserved = memory.Reserve("cam", "tenant", 3, TimeSpan.FromSeconds(30), out _);
  });
  Assert.False(reserved);
  smtp.Exit();
  Assert.True(memory.Reserve("cam", "tenant", 3, TimeSpan.FromSeconds(30), out var ticket));
  Assert.False(memory.Reserve("cam", "tenant", 3, TimeSpan.FromSeconds(30), out _));
  memory.Release("cam", "tenant", ticket);
  Assert.True(memory.Reserve("cam", "tenant", 3, TimeSpan.FromSeconds(30), out _));
 }

 [Fact]
 public void ConcurrentReserveAndReleaseDoesNotStickTheCooldown()
 {
  var memory = new MemoryGate();
  var errors = new List<Exception>();
  var threads = Enumerable.Range(0, 16).Select(i => new Thread(() =>
  {
   try
   {
    for (var n = 0; n < 40; n++)
    {
     if (memory.Reserve("c" + i, "tenant", 100, TimeSpan.FromSeconds(30), out var ticket))
      memory.Release("c" + i, "tenant", ticket);
    }
   }
   catch (Exception ex) { lock (errors) errors.Add(ex); }
  })).ToArray();
  foreach (var thread in threads) thread.Start();
  foreach (var thread in threads) thread.Join();
  Assert.Empty(errors);
  Assert.True(memory.Reserve("after", "tenant", 1, TimeSpan.FromSeconds(30), out _));
 }

 [Fact]
 public async Task SmtpBusyBeforeSendDoesNotBlockTheNextMotionAlert()
 {
  await using var factory = new LiteFactory();
  factory.Mail.Busy = true;
  var client = factory.CreateClient();
  var login = await client.PostAsJsonAsync("/api/auth/login", new { username = "demo", password = "local-demo-change-me" });
  Assert.Equal(HttpStatusCode.OK, login.StatusCode);
  var access = (await login.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("accessToken").GetString()!;
  client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", access);
  Assert.Equal(HttpStatusCode.OK, (await client.PutAsJsonAsync("/api/guard/settings", new { recipientEmails = new[] { "owner@example.com" } })).StatusCode);
  var pairing = await client.PostAsync("/api/guard/devices/back/pairing", null);
  Assert.Equal(HttpStatusCode.OK, pairing.StatusCode);
  var code = (await pairing.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("code").GetString()!;
  var token = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)).TrimEnd('=').Replace('+', '-').Replace('/', '_');
  Assert.Equal(HttpStatusCode.OK, (await client.PostAsJsonAsync("/api/guard/device/pair", new { code, deviceToken = token })).StatusCode);
  var phone = factory.CreateClient();
  phone.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
  var jpeg = new byte[] { 0xFF, 0xD8, 0x11, 0xFF, 0xD9 };
  var blocked = await PostJpeg(phone, Guid.NewGuid(), jpeg);
  Assert.Equal(HttpStatusCode.ServiceUnavailable, blocked.StatusCode);
  Assert.Equal(0, factory.Mail.Sent);
  factory.Mail.Busy = false;
  var sent = await PostJpeg(phone, Guid.NewGuid(), jpeg);
  Assert.Equal(HttpStatusCode.OK, sent.StatusCode);
  Assert.Equal(1, factory.Mail.Sent);
 }

 static async Task<HttpResponseMessage> PostJpeg(HttpClient phone, Guid eventId, byte[] jpeg)
 {
  var content = new ByteArrayContent(jpeg);
  content.Headers.ContentType = new MediaTypeHeaderValue("image/jpeg");
  var request = new HttpRequestMessage(HttpMethod.Post, "/api/guard/device/photo?camera=back&reason=motion") { Content = content };
  request.Headers.Add("X-Guard-Event-ID", eventId.ToString("D"));
  request.Headers.Authorization = phone.DefaultRequestHeaders.Authorization;
  return await phone.SendAsync(request);
 }
}
