// Synthetic snapshots only. Each refresh must stand on its own, even after a household switch.
const assert = require('node:assert/strict');
const fs = require('node:fs');
const vm = require('node:vm');
const source = fs.readFileSync('wwwroot/app.js', 'utf8');
const ctx = vm.createContext({URL});
vm.runInContext(source.slice(source.indexOf('const homeTypes='), source.indexOf('function showHomeFreshness')), ctx);
const now = Date.parse('2026-01-01T01:02:03Z');
const motion = (zone, seconds, type='motion_detected') => ({
  zone, type, occurredAt:new Date(now - seconds * 1000).toISOString()
});
const check = (items, expected, enabled=true) => assert.deepEqual(
  [...ctx.motionZones({incidents:items, rule:{motionEnabled:enabled}}, now)], expected
);
check([motion('B', 0), motion('A', 120), motion('A', 90)], ['A','B']);
check([motion('A', 121), motion('B', 10), motion('C', -1)], []);
check([motion('A', 10), motion('A', 0), motion('C', 4,'heartbeat'), motion('B', 3,'person_near_vehicle')], []);
check([motion('A', 10), motion('B', 1)], [], false);
check([motion('C', 5), motion('B', 50), motion('A', 15)], ['B','A','C']);
check([], []);
assert.equal(ctx.phoneLink('https://home.test:8443/?token=private#x','gate'), 'https://home.test:8443/#phone-gate');
assert.equal(ctx.phoneLink('http://home.test','gate'), null);
assert.equal(ctx.phoneLink('https://localhost','gate'), null);
assert.equal(ctx.phoneLink('https://home.test','unknown'), null);
assert.equal(ctx.phoneLink('https://home.test','gate','door'),'https://home.test/#door-gate');
assert.equal(ctx.phoneLink('https://home.test','gate','unknown'),null);
const settings={motionEnabled:true,sensorEnabled:true,lingeringEnabled:true};
const warning=(incidents, rule=settings)=>ctx.signalWarning({incidents,rule},now);
const knock=motion('A',67,'door_vibration'), person=motion('A',1,'person_lingering');
assert.equal(warning([knock,person]).high,true);
assert.equal(warning([knock,motion('A',0)]).high,true);
assert.equal(warning([knock,motion('B',15)]).high,false);
assert.equal(warning([knock,motion('A',-1)]).high,false);
assert.equal(warning([knock,motion('A',121)]).high,false);
assert.equal(warning([knock,person],{...settings,sensorEnabled:false}).high,false);
assert.equal(warning([knock,person],{...settings,lingeringEnabled:false}).high,false);
assert.equal(warning([knock,person],{}).message,'');
assert.match(warning([motion('B',1,'vehicle_movement')]).message,/trên xe/);
assert.equal(warning([]).message,'');
console.log('PASS: time window, unique motion zones, rule, isolated snapshots and QR scope');
