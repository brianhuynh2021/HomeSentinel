using Xunit;
using Microsoft.AspNetCore.Http;
using System.Text.Json;

public class LiveCameraTests {
    static JsonElement Body(IResult result)=>JsonSerializer.SerializeToElement(((IValueHttpResult)result).Value);
    [Fact] public void LeaseIsScopedAndOldViewerCannotStopReplacement(){
        var key=new GuardDeviceIdentity(Guid.NewGuid().ToString(),"front");
        const string video="v=0\r\nm=video 9 RTP/AVP 96";
        var offer=new LiveMessage(Sdp:video);
        var id=Body(LiveCamera.Exchange(key,offer,true)).GetProperty("Id").GetString();
        Assert.False(Body(LiveCamera.Exchange(key with {TenantId="other"},new(),false)).TryGetProperty("sdp",out _));
        Assert.False(Body(LiveCamera.Exchange(key with {CameraId="back"},new(),false)).TryGetProperty("sdp",out _));
        LiveCamera.Exchange(key,new(id,video),false);
        Assert.Equal(video,Body(LiveCamera.Exchange(key,new(id),true)).GetProperty("sdp").GetString());
        LiveCamera.Exchange(key,offer,true);
        Assert.Equal(404,((IStatusCodeHttpResult)LiveCamera.Exchange(key,new(id,Stop:true),true)).StatusCode);
        Assert.Equal(409,((IStatusCodeHttpResult)LiveCamera.Exchange(key,new(id,video),false)).StatusCode);
    }
    [Theory]
    [InlineData("vehicle_missing",2)]
    [InlineData("vehicle_exited",3)]
    [InlineData("vehicle_shifted",2)]
    public void VehicleRules(string kind,int level){
        var rule=new HomeRule(true,true,true,true,0,0,1);
        var now=DateTimeOffset.UtcNow;
        Assert.Equal(level,new WarningWindow().Observe(kind,now,rule)!.Level);
        Assert.Null(new WarningWindow().Observe(kind,now,rule with {MotionEnabled=false,DepartureEnabled=false}));
        Assert.True(HomeSecurity.Valid(new("1","front",kind,now,0,null,"home")));
    }
}
