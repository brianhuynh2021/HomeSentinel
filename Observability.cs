using System.Diagnostics;
using System.Globalization;
using System.Text;

// Process-local metrics. Do not use camera, event or tenant IDs as labels.
static class Observability {
 static long requests, requestErrors, requestDurationTicks, processed, duplicates, workerErrors, invalid, published, publishErrors, rateLimited, quotaUnavailable, authVersionUnavailable;
 static readonly double[] durationBounds=[.005,.01,.025,.05,.1,.25,.5,1,2.5,5,10];
 static readonly long[] durationBuckets=new long[durationBounds.Length+1];
 public static void Request(long ticks, bool error) {
  Interlocked.Increment(ref requests); Interlocked.Add(ref requestDurationTicks,ticks); if(error) Interlocked.Increment(ref requestErrors);
  var seconds=ticks/(double)Stopwatch.Frequency; var i=Array.FindIndex(durationBounds,b=>seconds<=b); Interlocked.Increment(ref durationBuckets[i<0?durationBounds.Length:i]);
 }
 public static void Processed() => Interlocked.Increment(ref processed);
 public static void Duplicate() => Interlocked.Increment(ref duplicates);
 public static void WorkerError() => Interlocked.Increment(ref workerErrors);
 public static void Invalid() => Interlocked.Increment(ref invalid);
 public static void Published() => Interlocked.Increment(ref published);
 public static void PublishError() => Interlocked.Increment(ref publishErrors);
 public static void RateLimited() => Interlocked.Increment(ref rateLimited);
 public static void QuotaUnavailable() => Interlocked.Increment(ref quotaUnavailable);
 public static void AuthVersionUnavailable() => Interlocked.Increment(ref authVersionUnavailable);
 public static string Render() {
  var b=new StringBuilder();
  void Counter(string name, string help, long value) { b.Append("# HELP ").Append(name).Append(' ').Append(help).Append('\n').Append("# TYPE ").Append(name).Append(" counter\n").Append(name).Append(' ').Append(value.ToString(CultureInfo.InvariantCulture)).Append('\n'); }
  Counter("homesentinel_http_requests_total", "Completed HTTP requests except metrics scrapes.", Interlocked.Read(ref requests));
  Counter("homesentinel_http_server_errors_total", "HTTP requests returning status 500 or above.", Interlocked.Read(ref requestErrors));
  b.Append("# HELP homesentinel_http_duration_seconds_total Cumulative HTTP request duration in seconds.\n# TYPE homesentinel_http_duration_seconds_total counter\nhomesentinel_http_duration_seconds_total ").Append((Interlocked.Read(ref requestDurationTicks)/(double)Stopwatch.Frequency).ToString("R",CultureInfo.InvariantCulture)).Append('\n');
  b.Append("# HELP homesentinel_http_request_duration_seconds HTTP request duration histogram.").Append('\n').Append("# TYPE homesentinel_http_request_duration_seconds histogram").Append('\n');
  long cumulative=0; for(var i=0;i<durationBounds.Length;i++){cumulative+=Interlocked.Read(ref durationBuckets[i]);b.Append("homesentinel_http_request_duration_seconds_bucket{le=\"").Append(durationBounds[i].ToString("R",CultureInfo.InvariantCulture)).Append("\"} ").Append(cumulative).Append('\n');} cumulative+=Interlocked.Read(ref durationBuckets[^1]); b.Append("homesentinel_http_request_duration_seconds_bucket{le=\"+Inf\"} ").Append(cumulative).Append('\n').Append("homesentinel_http_request_duration_seconds_count ").Append(Interlocked.Read(ref requests)).Append('\n').Append("homesentinel_http_request_duration_seconds_sum ").Append((Interlocked.Read(ref requestDurationTicks)/(double)Stopwatch.Frequency).ToString("R",CultureInfo.InvariantCulture)).Append('\n');
  Counter("homesentinel_events_processed_total", "Events committed by this worker.", Interlocked.Read(ref processed));
  Counter("homesentinel_events_duplicate_total", "Events already committed when redelivered.", Interlocked.Read(ref duplicates));
  Counter("homesentinel_worker_errors_total", "Worker processing failures.", Interlocked.Read(ref workerErrors));
  Counter("homesentinel_events_invalid_total", "Invalid events successfully sent to dead letter.", Interlocked.Read(ref invalid));
  Counter("homesentinel_gateway_published_total", "Events acknowledged by broker and marked published.", Interlocked.Read(ref published));
  Counter("homesentinel_gateway_publish_errors_total", "Gateway publisher failures.", Interlocked.Read(ref publishErrors));
  Counter("homesentinel_rate_limited_requests_total", "Requests rejected by the shared Redis quota.", Interlocked.Read(ref rateLimited));
  Counter("homesentinel_quota_store_failures_total", "Requests rejected because the shared Redis quota store was unavailable.", Interlocked.Read(ref quotaUnavailable));
  Counter("homesentinel_auth_version_store_failures_total", "Requests rejected because the durable authorization version could not be read.", Interlocked.Read(ref authVersionUnavailable));
  return b.ToString();
 }
 public static void Configure(WebApplication app) {
  app.Use(async (context,next) => { if(context.Request.Path == "/metrics") { await next(); return; } var start=Stopwatch.GetTimestamp(); var failed=false; try { await next(); } catch { failed=true; throw; } finally { Request(Stopwatch.GetTimestamp()-start,failed || context.Response.StatusCode>=500); } });
  app.MapGet("/metrics", () => Results.Text(Render(),"text/plain; version=0.0.4; charset=utf-8"));
  app.MapGet("/livez", () => Results.Ok(new {status="ok"}));
 }
}
