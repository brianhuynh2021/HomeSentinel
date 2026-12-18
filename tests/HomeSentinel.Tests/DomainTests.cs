using Xunit;

public class DomainTests {
 static HomeEvent Event(string type="heartbeat", int duration=0, int hour=12) => new("id-1","front",type,new DateTimeOffset(2026,1,1,hour,0,0,TimeSpan.FromHours(7)),duration,null,"tenant");
 static HomeRule Rule(int start=23,int end=5,int minimum=30) => new(true,true,true,true,start,end,minimum,true);
 [Fact] public void ValidatesSyntheticEventAndRejectsMalformedInput() {
  Assert.True(HomeSecurity.Valid(Event("vehicle_detected_synthetic")));
  Assert.False(HomeSecurity.Valid(Event() with {TenantId=null}));
  Assert.False(HomeSecurity.Valid(Event() with {EventId=new string('x',101)}));
  Assert.False(HomeSecurity.Valid(Event() with {Type="vehicle_detected"}));
  Assert.False(HomeSecurity.Valid(Event() with {DurationSeconds=-1}));
  Assert.False(HomeSecurity.Valid(Event() with {Plate=new string('x',31)}));
 }
 [Theory]
 [InlineData(22, false)] [InlineData(23, true)] [InlineData(4, true)] [InlineData(5, false)]
 public void NightWindowIncludesStartAndExcludesEnd(int hour,bool expected) => Assert.Equal(expected,HomeRules.ShouldAlert(Event("person_near_vehicle",30,hour),Rule()));
 [Fact] public void ThresholdAndDisabledRuleAreEnforced() {
  Assert.False(HomeRules.ShouldAlert(Event("person_near_vehicle",29,23),Rule()));
  Assert.False(HomeRules.ShouldAlert(Event("person_near_vehicle",30,23),Rule() with {PersonEnabled=false}));
  Assert.True(HomeRules.ShouldAlert(Event("person_near_vehicle",30,12),Rule(0,0)));
  Assert.False(HomeRules.ShouldAlert(Event("unknown_vehicle"),Rule() with {UnknownEnabled=false}));
  Assert.True(HomeRules.ShouldAlert(Event("motion_detected"),Rule()));
  Assert.False(HomeRules.ShouldAlert(Event("vehicle_detected_synthetic"),Rule()));
 }
 [Theory]
 [InlineData("door_vibration")] [InlineData("vehicle_movement")] [InlineData("person_lingering")]
 public void PhysicalSignalsHaveIndependentRulesAndDescriptiveAlerts(string type) {
  var e=Event(type,60);
  Assert.True(HomeSecurity.Valid(e));
  Assert.True(HomeRules.ShouldAlert(e,Rule() with {MotionEnabled=false}));
  Assert.False(HomeRules.ShouldAlert(e,Rule() with {SensorEnabled=false,LingeringEnabled=false}));
  Assert.False(HomeSecurity.Valid(e with {TenantId=null}));
  if(type=="person_lingering")Assert.False(HomeSecurity.Valid(e with {DurationSeconds=59}));
 }
 [Fact] public void CacheKeysAreTenantScopedAndUnambiguous() {
  Assert.NotEqual(VehicleCacheKey.For("ab","c"),VehicleCacheKey.For("a","bc"));
  Assert.NotEqual(VehicleCacheKey.For("tenant-1","id"),VehicleCacheKey.For("tenant-2","id"));
  Assert.DoesNotContain("tenant-1",VehicleCacheKey.For("tenant-1","id"));
 }
 [Fact] public async Task SyntheticProviderIsDeterministicAndExplicitlyLabeled() {
  var provider=new SyntheticVehicleEnricher();var first=await provider.EnrichAsync("event-1",CancellationToken.None);
  Assert.Equal(first,await provider.EnrichAsync("event-1",CancellationToken.None));
  Assert.Equal("synthetic-v1",first.Provider);Assert.Contains(first.VehicleClass,new[]{"simulated-car","simulated-truck"});
  using var cancel=new CancellationTokenSource();cancel.Cancel();
  await Assert.ThrowsAnyAsync<OperationCanceledException>(async()=>await provider.EnrichAsync("event-1",cancel.Token));
 }
}
