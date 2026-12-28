using System.Security.Claims;
using Xunit;

public class BrowserGuardTests {
    static ClaimsPrincipal Account(string role)=>new(new ClaimsIdentity(new[]{
        new Claim(ClaimTypes.NameIdentifier,"user"),new Claim(ClaimTypes.Role,role),
        new Claim("tenant_id","home"),new Claim("auth_version","3")
    },"Bearer"));

    [Fact] public void PhotoLeaseIsZoneScopedAndIndependentOfPortalExpiry(){
        var now=DateTimeOffset.UtcNow;
        var lease=BrowserGuard.Create(Account("member"),"gate",now)!;
        Assert.Equal("home",lease.Tenant);
        Assert.Equal(3,lease.Version);
        Assert.True(lease.Allows("gate",now.AddMinutes(16)));
        Assert.False(lease.Allows("front",now));
        Assert.True(lease.Allows("gate",now.AddHours(12).AddSeconds(-1)));
        Assert.False(lease.Allows("gate",now.AddHours(12)));
        Assert.Null(BrowserGuard.Create(Account("viewer"),"gate",now));
        Assert.Null(BrowserGuard.Create(Account("owner"),"other",now));
    }
    [Fact] public void MailWindowSeparatesCamerasAndKeepsATenantCap(){
        Assert.Equal("homesentinel:guard-mail:a:front:person",GuardMailWindow.CameraKey("a","front","person"));
        Assert.Equal("homesentinel:guard-mail:a:cap:person",GuardMailWindow.TenantKey("a","person"));
        Assert.NotEqual(GuardMailWindow.CameraKey("a","front","person"),GuardMailWindow.CameraKey("a","back","person"));
        Assert.NotEqual(GuardMailWindow.CameraKey("a","front","person"),GuardMailWindow.CameraKey("a","front","motion"));
        Assert.NotEqual(GuardMailWindow.CameraKey("a","front","person"),GuardMailWindow.CameraKey("b","front","person"));
        Assert.NotEqual(GuardMailWindow.TenantKey("a","person"),GuardMailWindow.TenantKey("a","motion"));
        Assert.Equal(3,GuardMailWindow.TenantCameraCap);
    }
    [Fact] public void GuardDoesNotAcceptPortalAuthorization(){
        var token=new string('A',64);
        Assert.Null(BrowserGuard.ReadKey("Bearer "+token));
        Assert.Null(BrowserGuard.ReadKey("Guard "+new string('?',64)));
        Assert.NotNull(BrowserGuard.ReadKey("Guard "+token));
    }
}
