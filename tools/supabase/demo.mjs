// Negocio ficticio creado con los procesos y las API reales; nunca escribe directamente en las bases.
//   seed <estado> [ventas]          crea una carpeta nueva <estado>/demo/<id> con equipo, usuarios, productos y ventas
//   measure <estado> [ventas]       lo mismo y además cronometra (docs/sync-performance.md)
//   reconcile <estado> [ventas]     cronometra una cola retenida, su decisión y la entrega con límites estrictos
//   login <carpeta> <admin|cashier|viewer> [url]   imprime un token local para probar con curl
// Lo ejecuta scripts/supabase-local.sh, que entrega la configuración por variables de entorno.
import { spawn } from 'node:child_process';
import { createHmac, randomBytes, randomUUID } from 'node:crypto';
import { mkdirSync, readFileSync, statSync, writeFileSync } from 'node:fs';
import http from 'node:http';
import { join, resolve } from 'node:path';
import { setTimeout as sleep } from 'node:timers/promises';

const root = resolve(import.meta.dirname, '../..');
const [mode, target, option, address] = process.argv.slice(2);

function totp(secret) {
  const bits = [...secret].map(c => 'ABCDEFGHIJKLMNOPQRSTUVWXYZ234567'.indexOf(c).toString(2).padStart(5, '0')).join('');
  const counter = Buffer.alloc(8); counter.writeBigUInt64BE(BigInt(Math.floor(Date.now() / 30000)));
  const hash = createHmac('sha1', Buffer.from(bits.match(/.{8}/g).map(b => parseInt(b, 2)))).update(counter).digest();
  return String((hash.readUInt32BE(hash[19] & 15) & 0x7fffffff) % 1e6).padStart(6, '0');
}
async function call(base, method, path, body, token) {
  const response = await fetch(new URL(path, base), { method, body: body && JSON.stringify(body),
    headers: { ...(body && { 'Content-Type': 'application/json' }), ...(token && { Authorization: `Bearer ${token}` }) } });
  const text = await response.text();
  if (!response.ok) throw new Error(`${method} ${path}: ${response.status} ${text.slice(0, 300)}`);
  return text ? JSON.parse(text) : null;
}
async function login(base, user) {
  const { accessToken } = await call(base, 'POST', 'api/auth/login', { username: user.email, password: user.password, mfaCode: user.secret && totp(user.secret), emailCode: user.emailCode });
  return accessToken;
}
if (mode === 'login') {
  const user = JSON.parse(readFileSync(join(target, 'demo.json'), 'utf8')).users[option];
  if (!user) throw new Error('Rol: admin, cashier o viewer.');
  console.log(await login(address ?? 'http://127.0.0.1:5187/', user));
  process.exit();
}
if (!['seed', 'measure', 'reconcile'].includes(mode)) throw new Error('Use scripts/supabase-local.sh seed|measure|reconcile.');
const sales = Number(option ?? { seed: 25, measure: 1000, reconcile: 100 }[mode]);
if (!Number.isInteger(sales) || sales < 0 || sales > 5000) throw new Error('Ventas: 0 a 5000.');

const children = new Set();
process.on('exit', () => children.forEach(child => child.kill('SIGKILL')));
function start(project, args, env) {
  const kind = project.endsWith('Cli') ? 'tools' : 'src';
  const child = spawn('dotnet', [join(root, kind, project, 'bin/Debug/net10.0', `${project}.dll`), ...args],
    { cwd: root, env: { ...process.env, ASPNETCORE_ENVIRONMENT: 'Development', ...env }, stdio: ['ignore', 'pipe', 'pipe'] });
  child.log = ''; for (const stream of [child.stdout, child.stderr]) stream.on('data', data => child.log = (child.log + data).slice(-4000));
  child.done = new Promise(done => child.on('exit', code => { children.delete(child); done(code); }));
  children.add(child); return child;
}
async function run(project, args, env) {
  const child = start(project, args, env);
  if (await child.done !== 0) throw new Error(`${project} ${args[0]}: ${child.log}`);
}
async function until(condition, seconds, what) {
  for (const end = Date.now() + seconds * 1000; Date.now() < end; await sleep(5)) if (await condition()) return;
  throw new Error(`Tiempo agotado: ${what}`);
}
const listen = server => new Promise(done => server.listen(0, '127.0.0.1', () => done(server.address().port)));
const free = async () => { const server = http.createServer(), port = await listen(server); server.close(); return port; };
// Puerta contadora entre el equipo y la nube: solicitudes y bytes HTTP reales, sin TLS.
async function counter(url) {
  const seen = { requests: 0, limited: 0, down: false, sockets: [] }, { hostname, port } = new URL(url);
  const server = http.createServer((request, response) => {
    if (seen.down) return request.socket.destroy();
    seen.requests++;
    const upstream = http.request({ hostname, port, path: request.url, method: request.method, headers: request.headers },
      reply => { if (reply.statusCode === 429) seen.limited++; response.writeHead(reply.statusCode, reply.headers); reply.pipe(response); });
    upstream.on('error', () => response.destroy()); request.pipe(upstream);
  }).on('connection', socket => seen.sockets.push(socket));
  seen.url = `http://127.0.0.1:${await listen(server)}/`;
  seen.read = () => ({ requests: seen.requests, up: seen.sockets.reduce((n, s) => n + s.bytesRead, 0), down: seen.sockets.reduce((n, s) => n + s.bytesWritten, 0) });
  return seen;
}
const percentiles = values => { const v = values.toSorted((a, b) => a - b), at = p => Number(v[Math.ceil(v.length * p) - 1].toFixed(1)); return { p50: at(.5), p95: at(.95), p99: at(.99), max: at(1) }; };

const id = randomBytes(4).toString('hex'), folder = join(target, 'demo', id), database = join(folder, '.data/local.secure.db');
mkdirSync(folder, { recursive: true, mode: 0o700 });
const password = () => `Ficticia ${randomBytes(12).toString('hex')}`;
const user = role => ({ email: `${role}-${id}@example.test`, password: password() });
const demo = { master: password(), users: { admin: user('admin'), cashier: user('cashier'), viewer: user('viewer') } };
// El equipo de caja solo recibe la clave publicable.
const terminalEnv = { AGROPECUARIA_WORKSPACE: folder, AGROPECUARIA_MASTER_PASSWORD: demo.master,
  Supabase__SecretKey: '', ConnectionStrings__Cloud: '', ConnectionStrings__CloudMigrations: '' };
await run('Agropecuaria.LocalApi', ['--init-dev'], terminalEnv);
await run('Agropecuaria.Security.Cli', ['init', join(folder, 'recovery.key')], terminalEnv);
const { TenantId: tenant, StoreId: store } = JSON.parse(readFileSync(join(folder, '.data/development.json'), 'utf8')).Installation;
await run('Agropecuaria.Cloud.Api', ['--bootstrap-owner'], { Bootstrap__TenantId: tenant, Bootstrap__StoreId: store,
  Bootstrap__Email: demo.users.admin.email, AGROPECUARIA_CLOUD_OWNER_PASSWORD: demo.users.admin.password });

const [cloudPort, localPort] = [await free(), await free()], base = `http://127.0.0.1:${localPort}/`;
const authority = await counter(`http://127.0.0.1:${cloudPort}/`), identity = await counter(process.env.Supabase__Url);
const healthy = url => until(() => fetch(new URL('health', url)).then(r => r.ok, () => false), 30, url);
const startCloud = async limits => { const child = start('Agropecuaria.Cloud.Api', [], { Cloud__Port: cloudPort, ConnectionStrings__CloudMigrations: '', ...limits }); await healthy(`http://127.0.0.1:${cloudPort}/`); return child; };
let cloud = await startCloud();
const local = start('Agropecuaria.LocalApi', [], { ...terminalEnv, Supabase__Url: identity.url, Identity__AuthorityEndpoint: authority.url, Sync__Enabled: 'true', Sync__Mode: 'Cloud', LocalApi__Port: localPort });
await healthy(base);

const { admin, cashier, viewer } = demo.users;
admin.secret = (await call(base, 'POST', 'api/auth/mfa/enroll', { username: admin.email, password: admin.password })).secret;
// La primera entrada de un administrador también demuestra su buzón. Mailpit es el correo local de este entorno.
const mail = `http://127.0.0.1:${/^MAIL_PORT='(\d+)'$/m.exec(readFileSync(join(target, 'stack.env'), 'utf8'))[1]}/`;
await call(base, 'POST', 'api/auth/recovery', { email: admin.email });
await until(async () => {
  const { messages } = await call(mail, 'GET', `api/v1/search?query=${encodeURIComponent(`to:"${admin.email}"`)}`);
  if (messages.length) admin.emailCode = /\b\d{8}\b/.exec((await call(mail, 'GET', `api/v1/message/${messages[0].ID}`)).Text)?.[0];
  return admin.emailCode;
}, 15, 'correo de activación');
// Un equipo tiene una sola sesión: cada entrada cierra la anterior.
let token = await login(base, admin); delete admin.emailCode; const api = (method, path, body) => call(base, method, path, body, token);
const temporary = password();
for (const [role, person] of [['Cashier', cashier], ['Viewer', viewer]])
  await api('POST', 'api/admin/users', { operationId: randomUUID(), username: person.email, displayName: `${role} ficticio`, role, temporaryPassword: temporary });
for (const person of [cashier, viewer]) {
  token = await login(base, { ...person, password: temporary });
  await api('POST', 'api/auth/password', { currentPassword: temporary, newPassword: person.password });
}
token = await login(base, admin); await api('POST', 'api/admin/sync/enroll', { canWrite: true, replaceWriter: false });
const products = [['Concentrado ficticio', 'Weight', 'Quintal', 'Pound', 500], ['Maíz ficticio', 'Weight', 'Quintal', 'Pound', 350], ['Machete ficticio', 'Count', 'Piece', 'Piece', 6500]]
  .map(([name, dimension, openingUnit, unit, unitPriceMinor]) => ({ operationId: randomUUID(), productId: randomUUID(), name, dimension, openingUnit, openingQuantity: 9000, prices: [{ unit, unitPriceMinor }] }));
for (const product of products) await api('POST', 'api/products', product);
let shift; const openShift = () => api('POST', 'api/cash/open', { operationId: shift = randomUUID(), openingMinor: 10000 });
if (mode === 'reconcile') token = await login(base, cashier);
await openShift();
const status = () => api('GET', 'api/sync/status');
const drained = seconds => until(async () => (await status()).pendingCount === 0, seconds, 'eventos pendientes');
await drained(60);
let sold = 0;
async function sell() {
  const lines = products.slice(0, 1 + sold % 3), cashMinor = lines.reduce((sum, p) => sum + p.prices[0].unitPriceMinor, 0);
  const body = { operationId: randomUUID(), shiftId: shift, payment: { cashTenderedMinor: cashMinor }, lines: lines.map(p => ({ productId: p.productId, unit: p.prices[0].unit, quantity: 1 })) };
  const begin = performance.now(); await api('POST', 'api/sales', body); sold++; return performance.now() - begin;
}
async function batch(count) { const times = []; for (let i = 0; i < count; i++) times.push(await sell()); return times; }
const since = (before, after) => Object.fromEntries(Object.keys(after).map(key => [key, after[key] - before[key]]));
const seconds = begin => Number(((performance.now() - begin) / 1000).toFixed(2));
const size = () => ['', '-wal'].reduce((sum, suffix) => sum + (statSync(database + suffix, { throwIfNoEntry: false })?.size ?? 0), 0);

writeFileSync(join(folder, 'demo.json'), JSON.stringify(demo, null, 2), { mode: 0o600, flag: 'wx' });
if (mode === 'seed') { await batch(sales); await drained(120); }
else if (mode === 'reconcile') {
  const report = { host: `${process.platform}-${process.arch}`, sales }; let begin;
  // La baja ocurre en otra parte mientras la caja está sin conexión: sesión propia con contraseña y segundo factor.
  const auth = (path, body, bearer) => fetch(new URL(`auth/v1/${path}`, process.env.Supabase__Url), { method: 'POST', body: JSON.stringify(body ?? {}),
    headers: { apikey: process.env.Supabase__PublishableKey, 'Content-Type': 'application/json', ...(bearer && { Authorization: `Bearer ${bearer}` }) } }).then(r => r.json());
  const remote = await auth('token?grant_type=password', { email: admin.email, password: admin.password });
  const factor = remote.user.factors.find(f => f.status === 'verified').id, challenge = await auth(`factors/${factor}/challenge`, null, remote.access_token);
  const { access_token: strong } = await auth(`factors/${factor}/verify`, { challenge_id: challenge.id, code: totp(admin.secret) }, remote.access_token);
  const central = `http://127.0.0.1:${cloudPort}/`, users = `v1/tenants/${tenant}/stores/${store}/users`;
  const dismissed = (await call(central, 'GET', users, null, strong)).find(u => u.username === cashier.email);
  authority.down = true;
  report.offlineConfirmationMs = percentiles(await batch(sales));
  await call(central, 'PATCH', `${users}/${dismissed.id}`, { role: 'Cashier', isActive: false }, strong);
  authority.down = false; begin = performance.now(); token = await login(base, admin); report.administratorLoginSeconds = seconds(begin);
  const health = () => api('GET', 'api/sync/health');
  await until(async () => (await health()).reviewCount === sales, 180, 'ventas en revisión'); report.keptForReviewSeconds = seconds(begin);
  begin = performance.now(); const { items } = await api('GET', 'api/admin/reviews'); report.firstPageMs = Math.round(performance.now() - begin);
  const ids = [...items.map(i => i.eventId)];
  for (let after = items.at(-1).number; ids.length < sales; ) { const page = (await api('GET', `api/admin/reviews?after=${after}`)).items; ids.push(...page.map(i => i.eventId)); after = page.at(-1).number; }
  const decisions = []; const decided = performance.now();
  while (ids.length) { begin = performance.now(); await api('POST', 'api/admin/reviews/decisions', { operationId: randomUUID(), action: 'Regularize', eventIds: ids.splice(0, 100), reason: 'Medición con ventas ficticias' }); decisions.push(performance.now() - begin); }
  report.decisionsOf100Ms = percentiles(decisions); await drained(180); report.decisionToEmptyQueueSeconds = seconds(decided);
  // La misma cantidad de ventas con un servidor que solo admite 10 mensajes por segundo de este equipo.
  const own = (await api('GET', 'api/cash/shifts')).shifts.find(s => s.shiftId === shift);
  await api('POST', 'api/cash/close', { operationId: randomUUID(), shiftId: shift, expectedRevision: own.revision, countedMinor: own.expectedMinor, reason: 'Cierre administrativo de la medición' });
  await openShift(); await drained(60);
  cloud.kill('SIGKILL'); await cloud.done; await batch(sales); cloud = await startCloud({ Cloud__Limits__SyncPerSecond: 10, Cloud__Limits__SyncBurst: 10 });
  const before = authority.requests; authority.limited = 0; begin = performance.now(); await drained(180);
  Object.assign(report, { strictLimitSeconds: seconds(begin), strictLimitRequests: authority.requests - before, strictLimitRefusals: authority.limited });
  console.log(JSON.stringify({ tenant, store, sold, ...report }, null, 2));
}
else {
  const report = { host: `${process.platform}-${process.arch}`, sales }; let begin = performance.now(), traffic = authority.read(), bytes = size();
  report.localConfirmationMs = percentiles(await batch(sales)); report.salesSeconds = seconds(begin);
  begin = performance.now(); await drained(300); report.drainAfterLastSaleSeconds = seconds(begin);
  const used = since(traffic, authority.read());
  Object.assign(report, { authorityRequests: used.requests, uploadBytesPerSale: Math.round(used.up / sales), downloadBytesPerSale: Math.round(used.down / sales), sqliteBytesPerSale: Math.round((size() - bytes) / sales) });
  const acknowledged = [];
  for (let i = 0; i < 100; i++) { begin = performance.now(); await sell(); await drained(30); acknowledged.push(performance.now() - begin); }
  report.remoteAcknowledgementMs = percentiles(acknowledged);
  cloud.kill('SIGKILL'); await cloud.done;
  report.offlineConfirmationMs = percentiles(await batch(100)); report.pendingWhileOffline = (await status()).pendingCount;
  begin = performance.now(); cloud = await startCloud(); report.authorityStartSeconds = seconds(begin);
  begin = performance.now(); await drained(180); report.recoveryOf100SalesSeconds = seconds(begin);
  await sleep(5000); const [a, b] = [authority.read(), identity.read()]; await sleep(180000);
  report.idle180Seconds = { authority: since(a, authority.read()), identity: since(b, identity.read()) };
  console.log(JSON.stringify({ tenant, store, sold, ...report }, null, 2));
}
console.log(`Datos ficticios en ${folder} (${sold} ventas). Cuentas y frase maestra: demo.json. No versionar ni compartir.`);
process.exit();
