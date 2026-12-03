import http from 'k6/http';
import { check } from 'k6';
import { Counter } from 'k6/metrics';

const base = (__ENV.HOMESENTINEL_URL || 'http://localhost:8080').replace(/\/$/, '');
const apiRps = Number(__ENV.API_RPS || 10);
const eventRps = Number(__ENV.EVENT_RPS || 5);
const heartbeatRps = Number(__ENV.HEARTBEAT_RPS || 10);
const duration = __ENV.DURATION || '30s';
const preAllocatedVUs = Number(__ENV.PREALLOCATED_VUS || 50);
const maxVUs = Number(__ENV.MAX_VUS || 1000);
const failures = new Counter('homesentinel_load_failures_total');
const tokenPool = __ENV.TOKEN_POOL_FILE ? JSON.parse(open(__ENV.TOKEN_POOL_FILE)) : null;

for (const [name, value] of Object.entries({ API_RPS: apiRps, EVENT_RPS: eventRps, HEARTBEAT_RPS: heartbeatRps, PREALLOCATED_VUS: preAllocatedVUs, MAX_VUS: maxVUs })) {
  if (!Number.isInteger(value) || value < 1) throw new Error(`${name} must be a positive integer`);
}
if (maxVUs < preAllocatedVUs) throw new Error('MAX_VUS must be at least PREALLOCATED_VUS');

export const options = {
  summaryTrendStats: ['avg', 'min', 'med', 'p(95)', 'p(99)', 'max'],
  scenarios: {
    api_reads: { executor: 'constant-arrival-rate', rate: apiRps, timeUnit: '1s', duration, preAllocatedVUs, maxVUs, exec: 'apiRead' },
    camera_events: { executor: 'constant-arrival-rate', rate: eventRps, timeUnit: '1s', duration, preAllocatedVUs, maxVUs, exec: 'cameraEvent' },
    heartbeats: { executor: 'constant-arrival-rate', rate: heartbeatRps, timeUnit: '1s', duration, preAllocatedVUs, maxVUs, exec: 'heartbeat' },
  },
  thresholds: {
    http_req_failed: ['rate<0.01'],
    checks: ['rate>0.99'],
    dropped_iterations: ['count==0'],
  },
};

export function setup() {
  if (tokenPool !== null) {
    if (!Array.isArray(tokenPool) || tokenPool.length === 0 || tokenPool.some((token) => typeof token !== 'string' || !token.startsWith('eyJ'))) {
      throw new Error('TOKEN_POOL_FILE must contain a non-empty JSON array of bearer JWT strings');
    }
    return { authorization: tokenPool };
  }
  const response = http.post(`${base}/api/auth/login`, JSON.stringify({
    username: __ENV.HOMESENTINEL_USER || 'demo',
    password: __ENV.HOMESENTINEL_PASSWORD || 'local-demo-change-me',
    tenantId: __ENV.HOMESENTINEL_TENANT_ID || null,
  }), { headers: { 'Content-Type': 'application/json' } });
  if (response.status !== 200) throw new Error(`login failed: HTTP ${response.status}`);
  return { authorization: `Bearer ${response.json('accessToken')}` };
}

function request(path, expected, data, authorization) {
  const response = data
    ? http.post(`${base}${path}`, JSON.stringify(data), { headers: { Authorization: authorization, 'Content-Type': 'application/json' } })
    : http.get(`${base}${path}`, { headers: { Authorization: authorization } });
  const ok = check(response, { [`${path} returns HTTP ${expected}`]: (r) => r.status === expected });
  if (!ok) failures.add(1);
  return response;
}

function tokenFor(data) {
  return Array.isArray(data.authorization) ? data.authorization[(__VU - 1) % data.authorization.length] : data.authorization;
}

export function apiRead(data) {
  const path = Math.random() < 0.75 ? '/api/home' : '/api/home/incidents';
  request(path, 200, null, tokenFor(data));
}

function eventPayload(type) {
  const camera = ['front', 'gate', 'back'][(__VU + __ITER) % 3];
  return {
    eventId: `k6-${type}-${__VU}-${__ITER}-${Date.now()}`,
    cameraId: camera,
    type,
    occurredAt: new Date().toISOString(),
    durationSeconds: 0,
    plate: null,
  };
}

export function cameraEvent(data) {
  request('/api/home/events', 202, eventPayload('motion_detected'), tokenFor(data));
}

export function heartbeat(data) {
  request('/api/home/events', 202, eventPayload('heartbeat'), tokenFor(data));
}
