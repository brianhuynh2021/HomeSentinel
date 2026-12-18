using StackExchange.Redis;
using Xunit;

public class NightTests {
 [DependencyFact] public async Task OnlyRecentPulsesReachTheirOwnZone() {
  using var redis=await ConnectionMultiplexer.ConnectAsync(Environment.GetEnvironmentVariable("TEST_REDIS_URL")!);
  var bus=new NightBus(redis);
  var home=Guid.NewGuid().ToString("N");
  var zone=new GuardDeviceIdentity(home,"front");
  await bus.Pulse(zone,"camera");
  Assert.Null(await bus.Read(zone,false));
  Assert.NotNull(await bus.Read(zone,true));
  await bus.Pulse(zone,"sensor");
  var pulse=await bus.Read(zone,false);
  Assert.NotNull(pulse);
  Assert.Equal(pulse,await bus.Read(zone,true));
  Assert.Null(await bus.Read(new(home,"gate"),true));
  Assert.Null(await bus.Read(new("other","front"),true));
 }
 [Fact] public void CorrelationPreservesOrderAndNeverSuppressesImpacts() {
  var now=DateTimeOffset.Parse("2026-01-01T02:00:00+07:00");
  var rule=new HomeRule(true,true,true,true,0,0,60);
  HomeIncident Incident(string kind,int seconds)=>new(Guid.NewGuid().ToString(),"A","Door",kind,now.AddSeconds(-seconds),0,null);
  var events=new[]{Incident("door_vibration",2),Incident("motion_detected",40),Incident("person_lingering",140),Incident("motion_detected",-2)};
  var history=Enumerable.Range(0,4).Select(i=>new HomeAlert(i.ToString(),"A","Door","t","d",now.AddDays(-i-1),"false_alarm","motion_detected")).ToList();
  var result=HomeInsights.Build(rule,events,history,now);
  var summary=Assert.Single(result);
  Assert.True(summary.Priority);
  Assert.Equal(new[]{"motion_detected","door_vibration"},summary.Sequence.Select(s=>s.Type));
  Assert.NotNull(summary.Advice);
  Assert.False(Assert.Single(HomeInsights.Build(rule with {MotionEnabled=false},events,history,now)).Priority);
  Assert.Empty(HomeInsights.Build(rule,[],history,now));
  var basis=Enumerable.Range(1,5).Select(i=>events[1] with {OccurredAt=now.AddDays(-i).AddHours(10)}).ToList();
  Assert.Contains("5 ngày",Assert.Single(HomeInsights.Build(rule,events.Concat(basis),[],now)).Advice!);
  Assert.Null(Assert.Single(HomeInsights.Build(rule,events.Concat(basis.Select(e=>e with {Zone="Other"})),[],now)).Advice);
  Assert.Null(Assert.Single(HomeInsights.Build(rule,events.Concat(Enumerable.Repeat(basis[0],10)),[],now)).Advice);
 }
}
