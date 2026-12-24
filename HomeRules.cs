static class HomeRules {
 public static bool ShouldAlert(HomeEvent e, HomeRule rule) {
  var hour=e.OccurredAt.ToOffset(TimeSpan.FromHours(7)).Hour;
  var inWindow=rule.StartHour==rule.EndHour || (rule.StartHour<rule.EndHour ? hour>=rule.StartHour && hour<rule.EndHour : hour>=rule.StartHour || hour<rule.EndHour);
  return e.Type switch {
   "person_near_vehicle" => rule.PersonEnabled && inWindow && e.DurationSeconds>=rule.MinimumSeconds,
   "unknown_vehicle" => rule.UnknownEnabled,
   "vehicle_departed" or "vehicle_exited" or "vehicle_missing" => rule.DepartureEnabled,
   "vehicle_shifted" => rule.MotionEnabled,
   "motion_detected" or "asset_motion" => rule.MotionEnabled,
   "door_vibration" or "vehicle_movement" => rule.SensorEnabled,
   "person_lingering" => rule.LingeringEnabled && e.DurationSeconds>=60,
   _ => false
  };
 }
 public static (string Title,string Detail) DescribeAlert(HomeEvent e) => e.Type switch {
  "vehicle_missing" => ("Mất dấu xe","Camera không còn thấy xe. Kiểm tra xem có vật che khuất."),
  "vehicle_shifted" => ("Xe đổi vị trí","Vị trí xe trong ảnh thay đổi. Kiểm tra xe và góc camera."),
  "vehicle_exited" => ("Xe ra ngoài vùng canh","Tâm xe đã vượt ranh giới trong hai lần quan sát."),
  "person_near_vehicle" => ("Có người gần xe",$"Phát hiện người gần xe trong {e.DurationSeconds} giây. Hãy kiểm tra sự kiện."),
  "unknown_vehicle" => ("Xe chưa nhận diện tại khu vực",$"Xe {e.Plate ?? "chưa rõ biển số"} được ghi nhận; đây là sự kiện mô phỏng."),
  "asset_motion" => ("Chuyển động trong vùng tài sản","Hình ảnh thay đổi trong vùng đã khoanh. Hãy kiểm tra tài sản."),
  "motion_detected" => ("Phát hiện chuyển động","Camera điện thoại ghi nhận thay đổi hình ảnh; hãy kiểm tra. Không xác định được nguyên nhân."),
  "vehicle_departed" => ("Xe rời khu vực",$"Xe {e.Plate ?? "chưa rõ biển số"} rời vùng quan sát; đây là sự kiện mô phỏng."),
  "door_vibration" => ("Cửa rung nhiều lần","Điện thoại gắn trên cửa ghi nhận nhiều đợt rung trong 3 giây. Hãy kiểm tra cửa."),
  "vehicle_movement" => ("Cảm biến trên xe dịch chuyển","Điện thoại gắn trên xe bị nghiêng hoặc chuyển động kéo dài. Hãy kiểm tra xe và vị trí gắn máy."),
  "person_lingering" => ("Có người trong khung hình lâu",$"Camera liên tục thấy người trong khoảng {e.DurationSeconds} giây. Có thể có nhiều người khác nhau."),
  _ => throw new ArgumentOutOfRangeException(nameof(e))
 };
}
