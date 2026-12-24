// Genera una sola vez secretos locales aleatorios y vuelve a escribir kong.yml desde su plantilla.
// Uso: node init.mjs <carpeta de estado> <dev|test> <puerto base>. No imprime secretos.
import { createPrivateKey, generateKeyPairSync, randomBytes, randomUUID, sign } from 'node:crypto';
import { chmodSync, existsSync, mkdirSync, readFileSync, writeFileSync } from 'node:fs';
import { join } from 'node:path';

const [state, kind, base] = process.argv.slice(2);
const env = join(state, 'stack.env');
mkdirSync(state, { recursive: true, mode: 0o700 });

if (!existsSync(env)) {
  const port = Number(base);
  if (!Number.isInteger(port) || port < 1024 || port > 65500) throw new Error('Puerto base inválido.');
  const secret = () => randomBytes(32).toString('hex');
  const jwk = generateKeyPairSync('ec', { namedCurve: 'P-256' }).privateKey.export({ format: 'jwk' });
  const common = { kty: 'EC', kid: randomUUID(), use: 'sig', alg: 'ES256', crv: 'P-256', x: jwk.x, y: jwk.y };
  const encode = value => Buffer.from(JSON.stringify(value)).toString('base64url');
  const issuer = `http://127.0.0.1:${port + 1}/auth/v1`;
  const token = role => {
    const now = Math.floor(Date.now() / 1000);
    const body = `${encode({ alg: 'ES256', typ: 'JWT', kid: common.kid })}.${encode({ iss: issuer, role, iat: now, exp: now + 5 * 365 * 86400 })}`;
    const key = { key: createPrivateKey({ key: jwk, format: 'jwk' }), dsaEncoding: 'ieee-p1363' };
    return `${body}.${sign('sha256', Buffer.from(body), key).toString('base64url')}`;
  };
  const values = {
    API_PORT: port + 1, DB_PORT: port + 2, MAIL_PORT: port + 4,
    // Valor alto para las pruebas. En local todo llega desde una IP, así que estos límites no representan los de un proyecto alojado.
    AUTH_LIMIT: kind === 'test' ? 10000 : 150, JWT_EXPIRY: 3600,
    POSTGRES_PASSWORD: secret(), POS_OWNER_PASSWORD: secret(), POS_APP_PASSWORD: secret(), JWT_SECRET: secret(),
    PUBLISHABLE_KEY: `sb_publishable_${secret()}`, SECRET_KEY: `sb_secret_${secret()}`,
    ANON_JWT: token('anon'), SERVICE_JWT: token('service_role'),
    JWKS: JSON.stringify({ keys: [{ ...common, key_ops: ['verify'], ext: true }] }),
    JWT_KEYS: JSON.stringify([{ ...common, key_ops: ['sign', 'verify'], ext: true, d: jwk.d }]),
  };
  writeFileSync(env, Object.entries(values).map(([name, value]) => `${name}='${value}'\n`).join(''), { mode: 0o600, flag: 'wx' });
}

const values = Object.fromEntries([...readFileSync(env, 'utf8').matchAll(/^(\w+)='(.*)'$/gm)].map(m => [m[1], m[2]]));
const template = readFileSync(join(import.meta.dirname, 'kong.yml'), 'utf8');
// 0644 dentro de una carpeta 0700: el contenedor puede leerlo y otros usuarios del equipo no.
const gateway = join(state, 'kong.yml');
writeFileSync(gateway, template.replace(/@(\w+)@/g, (_, name) => values[name]));
chmodSync(gateway, 0o644);

// Configuración de cada proceso .NET, también para VS Code. El equipo de caja no recibe claves administrativas
// y el servidor no recibe pos_owner, reservado a migraciones y a los comandos del operador del servidor.
const url = `http://127.0.0.1:${values.API_PORT}/`;
const database = (user, password) => `Host=127.0.0.1;Port=${values.DB_PORT};Database=postgres;Username=${user};Password=${password};Search Path=pos;SSL Mode=Disable`;
for (const [name, entries] of Object.entries({
  terminal: { Supabase__Url: url, Supabase__PublishableKey: values.PUBLISHABLE_KEY, Identity__AuthorityEndpoint: 'http://127.0.0.1:5189/' },
  authority: { Supabase__Url: url, Supabase__SecretKey: values.SECRET_KEY, ConnectionStrings__Cloud: database('pos_app', values.POS_APP_PASSWORD) },
  owner: { ConnectionStrings__CloudMigrations: database('pos_owner', values.POS_OWNER_PASSWORD) },
})) writeFileSync(join(state, `${name}.env`), Object.entries(entries).map(([key, value]) => `${key}="${value}"\n`).join(''), { mode: 0o600 });
