# Migración de Firebase a Supabase

Realizada en el Sprint 01, en local y con datos ficticios. No existía una nube Firebase desplegada ni cuentas reales que trasladar. Decisión en [ADR 005](cloud-supabase.md).

## Qué se reemplazó

| Antes | Ahora |
|---|---|
| Firebase Auth REST en el POS | `SupabaseIdentity` detrás de `IIdentityProvider`, con clave publicable |
| Admin SDK en Cloud.Api | `SupabaseAuthentication` (JWT ES256 por JWKS y sesión viva) y `SupabaseAccounts` |
| Google Cloud Storage | `SupabaseImageObjects` detrás de `IImageObjects`, bucket privado |
| Emulador Firebase y PostgreSQL 18.6 suelto | [Entorno local único](supabase-local.md) |
| Autoridad SQLite de desarrollo | Retirada. La autoridad central solo usa PostgreSQL |

No quedan paquetes, configuración ni procesos de Firebase o Google Cloud. Las menciones restantes son historia: esta guía, notas de ADR, un comentario de SQLite y los textos de migraciones SQL que no se pueden editar.

## Identificadores

Los datos comerciales conservan todos sus identificadores: negocio, sucursal, operador, dispositivo, operación, evento, secuencia y cursor. Lo que cambia es la relación con el proveedor.

- `cloud_memberships.uid` pasa a ser el **principal interno**. Mantiene los valores históricos y ya no representa una cuenta de Firebase.
- La migración 009 crea `cloud_identities`, con la relación única `(emisor, sujeto) → principal`. El JWT solo aporta emisor y sujeto; el permiso sale de la membresía.
- En SQLite la columna sigue llamándose `operators.firebase_uid` y guarda el principal. El esquema permanece en la versión 9 porque el servicio Windows rechaza otro esquema al actualizar y cambiar solo un nombre habría invalidado las actualizaciones MSI y los respaldos vigentes.

## Cuentas anteriores

Las contraseñas, los secretos y los tokens de Firebase no se importan. Cada membresía sin identidad se vincula así:

```bash
bash scripts/supabase-local.sh link-identities
```

1. Se crea en Supabase una cuenta con el correo de la membresía y una contraseña aleatoria que nadie conoce.
2. La persona demuestra que controla el buzón: pide un código de recuperación y elige su contraseña.
3. Si es administradora, registra su segundo factor en el primer acceso.

Si ya existe una cuenta con ese correo que este proceso no creó, **no se adopta**. Se informa el identificador del operador para revisión manual. El comando se puede repetir. Las sesiones locales del proveedor anterior terminan y exigen un acceso en línea; las ventas pendientes se conservan.

## Base PostgreSQL anterior

`scripts/postgres-dev.sh` se retiró. El contenedor `agro-cm-pg-…` y su volumen no se tocaron: contienen el esquema en su versión 2 y ningún registro comercial. Si alguna copia tuviera datos, se trasladan así, sin modificar el origen:

1. En el servidor anterior, copiar la base y renombrar el esquema de la copia, porque el destino usa `pos`:

   ```sql
   CREATE DATABASE traslado TEMPLATE postgres;
   \c traslado
   ALTER SCHEMA public RENAME TO pos;
   ```

2. Exportar con el `pg_dump` del servidor de origen: `pg_dump --schema=pos --no-owner --no-privileges traslado`.
3. En el entorno nuevo, con `pos` vacío, importar como `pos_owner` y en una sola transacción, omitiendo la línea `CREATE SCHEMA pos`.
4. Ejecutar `migrate`. Verifica el hash de las migraciones aplicadas y añade las que falten, incluida la seguridad por fila.
5. Comparar recuentos, última secuencia y cursor por sucursal antes de vincular identidades.
