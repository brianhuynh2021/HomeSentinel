using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Collections.Concurrent;
using Microsoft.AspNetCore.Routing;
using OpenTelemetry;
using OpenTelemetry.Resources;
using OpenTelemetry.Trace;

// Process-local metrics. Do not use camera, event or tenant IDs as labels.
static class Observability {
 static readonly ActivitySource EventActivities = new("HomeSentinel.Events", "1.0.0");
 public static ActivitySource Events => EventActivities;
 static long requests, requestErrors, requestDurationTicks, httpActive, processed, duplicates, workerErrors, invalid, published, publishErrors, rateLimited, quotaUnavailable, authVersionUnavailable, enrichmentCompleted, enrichmentAttemptsFailed, enrichmentFailed, enrichmentActive, enrichmentStale, gatewayOutboxPending, gatewayPublishersActive;
 static long authHashRejected, authHashOps, authHashTicks, authHashWaitTicks, authHashActive, smtpRejected, smtpWaitTicks, smtpInFlight, pushStale, pushClaimed, offlineSkipped, offlineFailed, offlineAlerts, offlineScanTicks, offlineLastSuccessUnix;
 static double gatewayOutboxOldestAgeSeconds, gatewayOutboxObservedAt;
 static readonly double[] durationBounds=[.005,.01,.025,.05,.1,.25,.5,1,2.5,5,10];
 static readonly long[] durationBuckets=new long[durationBounds.Length+1];
 static readonly ConcurrentDictionary<(string Method,string Route,int Status),long> routeRequests=new();
 public static void HttpActive(int delta) => Interlocked.Add(ref httpActive, delta);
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
 public static void EnrichmentCompleted() => Interlocked.Increment(ref enrichmentCompleted);
 public static void EnrichmentAttemptFailed(bool terminal) { Interlocked.Increment(ref enrichmentAttemptsFailed); if(terminal)Interlocked.Increment(ref enrichmentFailed); }
 public static void EnrichmentActive(int delta) => Interlocked.Add(ref enrichmentActive, delta);
 public static void EnrichmentStale() => Interlocked.Increment(ref enrichmentStale);
 public static void GatewayPublishActive(int delta) => Interlocked.Add(ref gatewayPublishersActive, delta);
 public static void AuthHashRejected() => Interlocked.Increment(ref authHashRejected);
 public static void AuthHashQueueWait(TimeSpan wait) => Interlocked.Add(ref authHashWaitTicks, (long)(wait.Ticks * (double)Stopwatch.Frequency / TimeSpan.TicksPerSecond));
 public static void AuthHashActive(int delta) => Interlocked.Add(ref authHashActive, delta);
 public static void AuthHashDuration(long ticks) { Interlocked.Increment(ref authHashOps); Interlocked.Add(ref authHashTicks, ticks); }
 public static void SmtpRejected() => Interlocked.Increment(ref smtpRejected);
 public static void SmtpQueueWait(TimeSpan wait) => Interlocked.Add(ref smtpWaitTicks, (long)(wait.Ticks * (double)Stopwatch.Frequency / TimeSpan.TicksPerSecond));
 public static void SmtpInFlight(int delta) => Interlocked.Add(ref smtpInFlight, delta);
 public static void PushClaimed(int count) => Interlocked.Add(ref pushClaimed, count);
 public static void PushStale() => Interlocked.Increment(ref pushStale);
 public static void OfflineScanSkipped() => Interlocked.Increment(ref offlineSkipped);
 public static void OfflineScanFailed() => Interlocked.Increment(ref offlineFailed);
 public static void OfflineScanCompleted(TimeSpan duration, int alerts) {
  Interlocked.Add(ref offlineScanTicks, (long)(duration.Ticks * (double)Stopwatch.Frequency / TimeSpan.TicksPerSecond));
  Interlocked.Add(ref offlineAlerts, Math.Max(0, alerts));
  Interlocked.Exchange(ref offlineLastSuccessUnix, DateTimeOffset.UtcNow.ToUnixTimeSeconds());
 }
 public static void GatewayOutboxBacklog(long pending,double oldestAgeSeconds) { Interlocked.Exchange(ref gatewayOutboxPending,Math.Max(0,pending)); Interlocked.Exchange(ref gatewayOutboxOldestAgeSeconds,Math.Max(0,oldestAgeSeconds)); Interlocked.Exchange(ref gatewayOutboxObservedAt,DateTimeOffset.UtcNow.ToUnixTimeSeconds()); }
 public static string Render() {
  var b=new StringBuilder();
  void Counter(string name, string help, long value) { b.Append("# HELP ").Append(name).Append(' ').Append(help).Append('\n').Append("# TYPE ").Append(name).Append(" counter\n").Append(name).Append(' ').Append(value.ToString(CultureInfo.InvariantCulture)).Append('\n'); }
  Gauge(b, "homesentinel_http_active_requests", "HTTP requests currently inside the pipeline, except metrics scrapes.", Interlocked.Read(ref httpActive));
  Counter("homesentinel_http_requests_total", "Completed HTTP requests except metrics scrapes.", Interlocked.Read(ref requests));
  b.Append("# HELP homesentinel_http_route_requests_total Completed HTTP requests grouped by bounded route template, method and status code.\n# TYPE homesentinel_http_route_requests_total counter\n");
  foreach(var item in routeRequests.OrderBy(x=>x.Key.Route,StringComparer.Ordinal).ThenBy(x=>x.Key.Method,StringComparer.Ordinal).ThenBy(x=>x.Key.Status))
   b.Append("homesentinel_http_route_requests_total{method=\"").Append(Escape(item.Key.Method)).Append("\",route=\"").Append(Escape(item.Key.Route)).Append("\",status=\"").Append(item.Key.Status).Append("\"} ").Append(item.Value).Append('\n');
  Counter("homesentinel_http_server_errors_total", "HTTP requests returning status 500 or above.", Interlocked.Read(ref requestErrors));
  b.Append("# HELP homesentinel_http_duration_seconds_total Cumulative HTTP request duration in seconds.\n# TYPE homesentinel_http_duration_seconds_total counter\nhomesentinel_http_duration_seconds_total ").Append((Interlocked.Read(ref requestDurationTicks)/(double)Stopwatch.Frequency).ToString("R",CultureInfo.InvariantCulture)).Append('\n');
  b.Append("# HELP homesentinel_http_request_duration_seconds HTTP request duration histogram.").Append('\n').Append("# TYPE homesentinel_http_request_duration_seconds histogram").Append('\n');
  long cumulative=0; for(var i=0;i<durationBounds.Length;i++){cumulative+=Interlocked.Read(ref durationBuckets[i]);b.Append("homesentinel_http_request_duration_seconds_bucket{le=\"").Append(durationBounds[i].ToString("R",CultureInfo.InvariantCulture)).Append("\"} ").Append(cumulative).Append('\n');} cumulative+=Interlocked.Read(ref durationBuckets[^1]); b.Append("homesentinel_http_request_duration_seconds_bucket{le=\"+Inf\"} ").Append(cumulative).Append('\n').Append("homesentinel_http_request_duration_seconds_count ").Append(Interlocked.Read(ref requests)).Append('\n').Append("homesentinel_http_request_duration_seconds_sum ").Append((Interlocked.Read(ref requestDurationTicks)/(double)Stopwatch.Frequency).ToString("R",CultureInfo.InvariantCulture)).Append('\n');
  Counter("homesentinel_vehicle_enrichment_completed_total", "Synthetic enrichment jobs completed by this worker.", Interlocked.Read(ref enrichmentCompleted));
  Counter("homesentinel_vehicle_enrichment_attempt_failures_total", "Failed synthetic enrichment attempts by this worker.", Interlocked.Read(ref enrichmentAttemptsFailed));
  Counter("homesentinel_vehicle_enrichment_failed_total", "Synthetic enrichment jobs reaching the retry limit by this worker.", Interlocked.Read(ref enrichmentFailed));
  Counter("homesentinel_events_processed_total", "Events committed by this worker.", Interlocked.Read(ref processed));
  Counter("homesentinel_events_duplicate_total", "Events already committed when redelivered.", Interlocked.Read(ref duplicates));
  Counter("homesentinel_worker_errors_total", "Worker processing failures.", Interlocked.Read(ref workerErrors));
  Counter("homesentinel_events_invalid_total", "Invalid events successfully sent to dead letter.", Interlocked.Read(ref invalid));
  Counter("homesentinel_gateway_published_total", "Events acknowledged by broker and marked published.", Interlocked.Read(ref published));
  Counter("homesentinel_gateway_publish_errors_total", "Gateway publisher failures.", Interlocked.Read(ref publishErrors));
  b.Append("# HELP homesentinel_gateway_outbox_pending_events Pending events in the durable gateway outbox.\n# TYPE homesentinel_gateway_outbox_pending_events gauge\nhomesentinel_gateway_outbox_pending_events ").Append(Interlocked.Read(ref gatewayOutboxPending)).Append('\n');
  b.Append("# HELP homesentinel_gateway_outbox_oldest_pending_age_seconds Age of the oldest pending outbox event.\n# TYPE homesentinel_gateway_outbox_oldest_pending_age_seconds gauge\nhomesentinel_gateway_outbox_oldest_pending_age_seconds ").Append(Interlocked.CompareExchange(ref gatewayOutboxOldestAgeSeconds,0,0).ToString("R",CultureInfo.InvariantCulture)).Append('\n');
  b.Append("# HELP homesentinel_gateway_outbox_observation_timestamp_seconds Unix time when the gateway outbox gauges were last refreshed.\n# TYPE homesentinel_gateway_outbox_observation_timestamp_seconds gauge\nhomesentinel_gateway_outbox_observation_timestamp_seconds ").Append(Interlocked.CompareExchange(ref gatewayOutboxObservedAt,0,0).ToString("R",CultureInfo.InvariantCulture)).Append('\n');
  Counter("homesentinel_rate_limited_requests_total", "Requests rejected by the shared Redis quota.", Interlocked.Read(ref rateLimited));
  Counter("homesentinel_quota_store_failures_total", "Requests rejected because the shared Redis quota store was unavailable.", Interlocked.Read(ref quotaUnavailable));
  Counter("homesentinel_auth_version_store_failures_total", "Requests rejected because the durable authorization version could not be read.", Interlocked.Read(ref authVersionUnavailable));
  Counter("homesentinel_auth_hash_rejected_total", "Password hashes rejected because the CPU gate was full.", Interlocked.Read(ref authHashRejected));
  Counter("homesentinel_auth_hash_operations_total", "Password hashes that ran inside the CPU gate.", Interlocked.Read(ref authHashOps));
  b.Append("# HELP homesentinel_auth_hash_duration_seconds_total Cumulative PBKDF2 time.\n# TYPE homesentinel_auth_hash_duration_seconds_total counter\nhomesentinel_auth_hash_duration_seconds_total ").Append(Seconds(authHashTicks)).Append('\n');
  b.Append("# HELP homesentinel_auth_hash_queue_wait_seconds_total Time spent waiting for a password-hash slot.\n# TYPE homesentinel_auth_hash_queue_wait_seconds_total counter\nhomesentinel_auth_hash_queue_wait_seconds_total ").Append(Seconds(authHashWaitTicks)).Append('\n');
  Gauge(b, "homesentinel_auth_hash_active", "Password hashes running in this process.", Interlocked.Read(ref authHashActive));
  Counter("homesentinel_smtp_rejected_total", "SMTP sends rejected because the process gate was full.", Interlocked.Read(ref smtpRejected));
  b.Append("# HELP homesentinel_smtp_queue_wait_seconds_total Time spent waiting for an SMTP slot.\n# TYPE homesentinel_smtp_queue_wait_seconds_total counter\nhomesentinel_smtp_queue_wait_seconds_total ").Append(Seconds(smtpWaitTicks)).Append('\n');
  Gauge(b, "homesentinel_smtp_inflight", "SMTP deliveries started and not finished in this process.", Interlocked.Read(ref smtpInFlight));
  Counter("homesentinel_push_jobs_claimed_total", "Web Push jobs claimed by this process.", Interlocked.Read(ref pushClaimed));
  Counter("homesentinel_push_stale_completions_total", "Web Push completions ignored because the claim was no longer owned.", Interlocked.Read(ref pushStale));
  Counter("homesentinel_offline_scan_skipped_total", "Offline scans skipped because another scan owns the cycle or is still running.", Interlocked.Read(ref offlineSkipped));
  Counter("homesentinel_offline_scan_failures_total", "Offline scans that failed before commit.", Interlocked.Read(ref offlineFailed));
  Counter("homesentinel_offline_alerts_created_total", "Offline alerts inserted by scans in this process.", Interlocked.Read(ref offlineAlerts));
  b.Append("# HELP homesentinel_offline_scan_duration_seconds_total Cumulative successful offline scan time.\n# TYPE homesentinel_offline_scan_duration_seconds_total counter\nhomesentinel_offline_scan_duration_seconds_total ").Append(Seconds(offlineScanTicks)).Append('\n');
  Gauge(b, "homesentinel_offline_last_success_timestamp_seconds", "Unix time of the last committed offline scan in this process.", Interlocked.Read(ref offlineLastSuccessUnix));
  Gauge(b, "homesentinel_gateway_publishers_active", "Gateway publish attempts holding a database connection in this process.", Interlocked.Read(ref gatewayPublishersActive));
  Gauge(b, "homesentinel_vehicle_enrichment_active", "Vehicle enrichment jobs whose provider call is in flight.", Interlocked.Read(ref enrichmentActive));
  Counter("homesentinel_vehicle_enrichment_stale_total", "Vehicle enrichment completions ignored because the claim changed.", Interlocked.Read(ref enrichmentStale));
  AppendRuntime(b);
  return b.ToString();
 }
 static string Seconds(long ticks) => (Interlocked.Read(ref ticks) / (double)Stopwatch.Frequency).ToString("R", CultureInfo.InvariantCulture);
 static void Gauge(StringBuilder b, string name, string help, long value) {
  b.Append("# HELP ").Append(name).Append(' ').Append(help).Append('\n').Append("# TYPE ").Append(name).Append(" gauge\n").Append(name).Append(' ').Append(Math.Max(0, value).ToString(CultureInfo.InvariantCulture)).Append('\n');
 }
 static void AppendRuntime(StringBuilder b) {
  ThreadPool.GetAvailableThreads(out var workers, out var io);
  ThreadPool.GetMaxThreads(out var maxWorkers, out var maxIo);
  Gauge(b, "homesentinel_threadpool_available_workers", "ThreadPool worker threads available to this process.", workers);
  Gauge(b, "homesentinel_threadpool_max_workers", "ThreadPool worker thread maximum for this process.", maxWorkers);
  Gauge(b, "homesentinel_threadpool_available_io", "ThreadPool I/O threads available to this process.", io);
  Gauge(b, "homesentinel_threadpool_max_io", "ThreadPool I/O thread maximum for this process.", maxIo);
  Gauge(b, "homesentinel_threadpool_pending_work_items", "Work items queued on the ThreadPool.", ThreadPool.PendingWorkItemCount);
  b.Append("# HELP homesentinel_threadpool_completed_work_items_total Work items the ThreadPool has completed.\n# TYPE homesentinel_threadpool_completed_work_items_total counter\nhomesentinel_threadpool_completed_work_items_total ").Append(ThreadPool.CompletedWorkItemCount.ToString(CultureInfo.InvariantCulture)).Append('\n');
  Gauge(b, "homesentinel_process_working_set_bytes", "Process working set sampled at scrape time.", Environment.WorkingSet);
  Gauge(b, "homesentinel_gc_heap_bytes", "Managed heap size sampled at scrape time.", GC.GetTotalMemory(false));
  Gauge(b, "homesentinel_gc_collections_gen0", "Generation 0 garbage collections in this process.", GC.CollectionCount(0));
  Gauge(b, "homesentinel_gc_collections_gen1", "Generation 1 garbage collections in this process.", GC.CollectionCount(1));
  Gauge(b, "homesentinel_gc_collections_gen2", "Generation 2 garbage collections in this process.", GC.CollectionCount(2));
 }
 static string Escape(string value)=>value.Replace("\\","\\\\").Replace("\"","\\\"").Replace("\n","\\n");
 static string BoundedMethod(string method)=>method is "GET" or "POST" or "PUT" or "PATCH" or "DELETE" or "HEAD" or "OPTIONS"?method:"OTHER";
 public static void ConfigureLogging(ILoggingBuilder logging) {
  logging.ClearProviders();
  logging.AddJsonConsole(options=>options.IncludeScopes=true);
  logging.AddFilter("Microsoft.AspNetCore",LogLevel.Warning);
 }
 public static void ConfigureTelemetry(IServiceCollection services, string serviceName) {
  var endpoint=Environment.GetEnvironmentVariable("OTEL_EXPORTER_OTLP_ENDPOINT");
  services.AddOpenTelemetry().ConfigureResource(resource=>resource.AddService(serviceName))
   .WithTracing(tracing=>{
    tracing.SetSampler(new ParentBasedSampler(new TraceIdRatioBasedSampler(
      double.TryParse(Environment.GetEnvironmentVariable("OTEL_TRACES_SAMPLER_ARG"),CultureInfo.InvariantCulture,out var ratio)?Math.Clamp(ratio,0,1):1)));
    tracing.AddProcessor(new SensitiveSpanTagProcessor());
    tracing.AddAspNetCoreInstrumentation(options=>options.RecordException=false)
      .AddHttpClientInstrumentation(options=>options.RecordException=false)
      .AddSource("HomeSentinel.Events").AddSource("Npgsql");
    if(!string.IsNullOrWhiteSpace(endpoint))tracing.AddOtlpExporter(options=>options.Endpoint=new Uri(endpoint));
   });
 }
 sealed class SensitiveSpanTagProcessor : BaseProcessor<Activity> {
  public override void OnEnd(Activity activity) {
   foreach(var tag in activity.TagObjects) {
    var key=tag.Key;
    if(key is "url.full" or "url.query" or "http.target" or "db.statement" or "db.query.text" or "enduser.id" or "user.id")activity.SetTag(key,null);
   }
  }
 }
 public static void Configure(WebApplication app) {
  app.Use(async (context,next) => {
   if(context.Request.Path=="/metrics"){await next();return;}
   HttpActive(1);
   context.Response.OnStarting(static state=>{
    var http=(HttpContext)state;http.Response.Headers["X-Request-ID"]=http.TraceIdentifier;
    if(Activity.Current is { } activity)http.Response.Headers["X-Trace-ID"]=activity.TraceId.ToString();
    return Task.CompletedTask;
   },context);
   var start=Stopwatch.GetTimestamp();Exception? failure=null;
   try{await next();}catch(Exception ex){failure=ex;throw;}
   finally{
    HttpActive(-1);
    var elapsed=Stopwatch.GetTimestamp()-start;var durationMs=elapsed*1000d/Stopwatch.Frequency;
    var status=failure is null?context.Response.StatusCode:500;Request(elapsed,failure is not null||status>=500);
    var endpoint=context.GetEndpoint() as RouteEndpoint;var route=endpoint?.RoutePattern.RawText??"unmatched";var method=BoundedMethod(context.Request.Method);
    routeRequests.AddOrUpdate((method,route,status),1,static (_,count)=>count+1);
    if(failure is not null||status>=500||durationMs>=1000){
     var logger=context.RequestServices.GetRequiredService<ILoggerFactory>().CreateLogger("HomeSentinel.Http");
     using(logger.BeginScope(new Dictionary<string,object?>{{"RequestId",context.TraceIdentifier},{"TraceId",Activity.Current?.TraceId.ToString()??"unavailable"},{"Method",method},{"Route",route},{"StatusCode",status}})){
      if(failure is not null)logger.LogError(failure,"HTTP request failed after {DurationMs} ms",Math.Round(durationMs,2));
      else if(status>=500)logger.LogWarning("HTTP request returned a server error after {DurationMs} ms",Math.Round(durationMs,2));
      else logger.LogWarning("Slow HTTP request completed after {DurationMs} ms",Math.Round(durationMs,2));
     }
    }
   }
  });
  app.MapGet("/metrics", () => Results.Text(Render(),"text/plain; version=0.0.4; charset=utf-8"));
  app.MapGet("/livez", () => Results.Ok(new {status="ok"}));
 }
}
