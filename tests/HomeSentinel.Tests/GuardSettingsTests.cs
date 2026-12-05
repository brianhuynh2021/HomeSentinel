using Npgsql;
using Xunit;

public class GuardSettingsTests {
 [DependencyFact] public async Task RecipientIsScopedToHousehold() {
  var schema="guard_test_"+Guid.NewGuid().ToString("N");
  var baseConnection=Environment.GetEnvironmentVariable("TEST_DATABASE_URL")!;
  await using var admin=new NpgsqlConnection(baseConnection);
  await admin.OpenAsync();
  await using(var create=new NpgsqlCommand($"CREATE SCHEMA {schema}",admin))await create.ExecuteNonQueryAsync();
  try {
   var connection=new NpgsqlConnectionStringBuilder(baseConnection){SearchPath=schema}.ConnectionString;
   await using(var c=new NpgsqlConnection(connection)) {
    await c.OpenAsync();
    await using var seed=new NpgsqlCommand("CREATE TABLE auth_tenants(tenant_id text PRIMARY KEY); INSERT INTO auth_tenants VALUES ('house-a'),('house-b')",c);
    await seed.ExecuteNonQueryAsync();
   }
   var settings=new GuardSettings(new Database(new Settings(connection,"unused")));
   await settings.Initialize();
   Assert.Empty(await settings.Get("house-a"));
   await settings.Set("house-a",["first@example.com","second@example.com"]);
   Assert.Empty(await settings.Get("house-b"));
   await settings.Set("house-b",["other@example.com"]);
   Assert.Equal(["first@example.com","second@example.com"],await settings.Get("house-a"));
   await settings.Set("house-a",["new@example.com","backup@example.com"]);
   Assert.Equal(["new@example.com","backup@example.com"],await settings.Get("house-a"));
   Assert.Equal(["other@example.com"],await settings.Get("house-b"));
  } finally {
   await using var drop=new NpgsqlCommand($"DROP SCHEMA {schema} CASCADE",admin);
   await drop.ExecuteNonQueryAsync();
  }
 }

 [Fact] public void RecipientListIgnoresMalformedStoredValues() {
  Assert.Equal(["first@example.com","second@example.com"],GuardEmails.Parse("first@example.com, second@example.com,SECOND@example.com,not-an-email"));
  Assert.Empty(GuardEmails.Parse(null));
 }
}
