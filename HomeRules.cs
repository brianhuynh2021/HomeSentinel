static class HomeRules {
 public static bool ShouldAlert(HomeEvent e, HomeRule rule) {
  var hour=e.OccurredAt.ToOffset(TimeSpan.FromHours(7)).Hour;
  var inWindow=rule.StartHour==rule.EndHour || (rule.StartHour<rule.EndHour ? hour>=rule.StartHour && hour<rule.EndHour : hour>=rule.StartHour || hour<rule.EndHour);
  return e.Type switch {"person_near_vehicle" => rule.PersonEnabled && inWindow && e.DurationSeconds>=rule.MinimumSeconds,"unknown_vehicle"=>rule.UnknownEnabled,"vehicle_departed"=>rule.DepartureEnabled,"motion_detected"=>rule.MotionEnabled,_=>false};
 }
}
