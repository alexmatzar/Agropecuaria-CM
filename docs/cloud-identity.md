# ADR 003 — identidad central y sesión local sin conexión

Decidido el 31 de octubre de 2026 con Firebase. Desde el 24 de diciembre de 2026 el proveedor es Supabase Auth, según [ADR 005](cloud-supabase.md); cambia el adaptador y se añade segundo factor, no la política de sesión. Verificado contra Supabase local. No hay proyecto remoto. [Cómo se migró](supabase-migration.md).

## Responsabilidades

Autenticación y autorización son decisiones distintas.

| Componente | Responsabilidad |
|---|---|
| Supabase Auth | Cuenta, contraseña, segundo factor, sesión y emisión de JWT. Alta pública desactivada |
| Cloud.Api | Verifica el JWT, comprueba que la sesión siga viva y decide permisos con la membresía vigente |
| PostgreSQL | Membresías, rol, límite de descuento, versión y vínculo de identidad, con [seguridad por fila](security.md#aislamiento-entre-negocios) |
| LocalApi / servicio Windows | Sesión opaca local, concesión offline y renovación |
| SQLite cifrada | Caché de permisos y token de renovación. Sin contraseñas ni derivados |
| WPF | Presentación. Recibe solo el token local opaco. Pantalla de login pendiente |

`IIdentityProvider` e `ICloudAuthority` no nombran al proveedor. El rol nunca se toma del JWT, de metadatos de usuario ni de lo que envíe la interfaz.

## Acceso y renovación

1. LocalApi envía correo y contraseña a Supabase Auth por HTTPS. En desarrollo se admite HTTP solo en loopback. El equipo usa la clave publicable; arranca con error si se configura otra.
2. Si la persona es administradora, se exige un código TOTP y la sesión sube a nivel `aal2`.
3. Cloud.Api valida firma ES256 contra JWKS, emisor, audiencia `authenticated`, vigencia, sujeto y sesión. Rechaza cuentas anónimas. Pregunta a Auth si la sesión sigue viva y busca `(emisor, sujeto)` en `cloud_identities`.
4. Concede hasta 24 horas para esa sucursal. LocalApi guarda permisos y token de renovación en SQLite cifrada y entrega a WPF un token aleatorio de 256 bits, del que solo persiste el hash.
5. La sesión anterior del equipo se cierra después de un acceso nuevo correcto.

El token de acceso vive en memoria. El de renovación rota en cada uso y **se guarda antes de cualquier otro paso**, para que un corte no deje la sesión con un token gastado. Una sola operación de identidad se ejecuta a la vez por equipo. Se renueva cuando faltan menos de cinco minutos; comprobar permisos no rota tokens.

Los permisos se comprueban al arrancar, cuando la descarga ordinaria anuncia un cambio en las personas de la sucursal y como máximo cada 15 minutos.

## Sin conexión

Una concesión dura como máximo **24 horas desde la última validación en línea correcta**. Una caída no la acorta ni la extiende. Vencida, se exige acceso en línea; no hay contraseña local alternativa. Las ventas pendientes permanecen y se envían con la credencial del dispositivo.

Solo una respuesta **firmada por la autoridad o el proveedor** como negación cierra una sesión: token de renovación rechazado, membresía denegada o cuenta bloqueada. Una página de un proxy, un 429, un 5xx, un 4xx desconocido o un tiempo agotado se tratan como caída. Una hora local equivocada tampoco cierra la sesión: no concede ni extiende plazos, y los cambios de rol confirmados se aplican igual.

**Límite de revocación.** Un equipo aislado no puede enterarse de una baja. Trabaja con sus permisos anteriores hasta que venza su concesión. Con conexión, la baja o el cambio de rol se detecta en la siguiente descarga: inmediata si hay ventas y alrededor de un minuto en reposo. Si la nube rechaza una venta, el equipo revisa la sesión en ese momento. El administrador central no depende de ese plazo, porque cada llamada a Cloud.Api vuelve a comprobar sesión y membresía.

## Errores distinguibles

Las respuestas incluyen `code`:

| `code` | Significado | Qué hacer |
|---|---|---|
| `no_internet` | El equipo no tiene red | Seguir vendiendo con la sesión vigente |
| `identity_unavailable` | Supabase Auth no responde o está saturado | Reintentar |
| `authority_unavailable` | Cloud.Api no responde | Reintentar |
| `rate_limited` | Demasiadas solicitudes | Esperar `Retry-After`. La sesión no cambia |
| `clock_skew` | La hora del equipo difiere más de dos minutos de la nube, o retrocedió mientras estaba apagado | Corregir fecha, hora y zona. La sesión sigue con su [plazo original](offline-session-security.md) |
| `invalid_credentials` | Correo o contraseña incorrectos | Corregir |
| `session_expired` | Venció la concesión de 24 horas | Entrar en línea |
| `session_revoked` | La sesión se cerró en otro lugar o localmente | Entrar en línea |
| `account_revoked` | Sin membresía activa en esta sucursal | Acudir a un administrador |
| `mfa_enrollment_required`, `mfa_required`, `mfa_invalid_code` | Falta registrar, enviar o corregir el segundo factor | Ver abajo |
| `email_verification_required` | El segundo factor de este administrador aún no se confirmó desde su correo | `POST /api/auth/recovery` y repetir el login con `emailCode` |
| `reauthentication_required` | El cambio pide un segundo factor reciente | `POST /api/auth/mfa/verify` |
| `invalid_recovery_code` | Código de correo incorrecto o vencido | Pedir otro |
| `access_denied` | El rol no permite la acción | — |

`GET /api/sync/status` añade en `errorCode`: `sync_rejected`, `integrity_error`, `enrollment_pending` y los [códigos de sincronización y conciliación](financial-reconciliation.md#códigos).

## Administración

Roles: Admin (operación y gestión), Cashier (consulta y venta), Viewer (consulta). Una persona puede tener roles distintos en varias sucursales. Cada administrador puede fijar el [límite de descuento de cada cajero](sale-adjustments.md).

- **Primer propietario.** Comando del servidor con `pos_owner`, una sola vez por sucursal. No existe por HTTP y nunca adopta una cuenta ya existente.
- **Altas.** Diario persistente por `OperationId` antes de llamar al proveedor. Si se pierde la respuesta, el reintento reconoce la cuenta por un sujeto determinista y completa la membresía una sola vez, tras comprobar de nuevo al administrador. El diario no guarda contraseñas. Un correo que ya pertenece a otra cuenta se rechaza.
- **Último administrador.** No se puede degradar ni desactivar, tampoco con dos solicitudes simultáneas.
- **Cambios sensibles.** Usuarios, límites, contraseñas, segundo factor y dispositivos exigen un código TOTP de los últimos 15 minutos.
- **Restablecer contraseña.** Pone una temporal y obliga a cambiarla. Se bloquea si la persona pertenece a otra sucursal, para que un administrador no se apropie de una identidad compartida.
- **Contraseñas del proveedor.** Al menos 15 caracteres y como máximo 72 bytes, que es lo que lee Supabase Auth. Una letra con tilde o una ñ ocupan dos.
- **Desactivar o cambiar rol** aumenta la versión de la membresía y queda auditado.

## Segundo factor y recuperación

`POST /api/auth/mfa/enroll` con correo y contraseña devuelve el secreto y su URI, una sola vez y solo si la cuenta no tiene ya un factor. El siguiente login con `mfaCode` lo confirma en el proveedor.

**Un administrador, además, demuestra su correo una vez por cada aplicación nueva.** La autoridad responde `email_verification_required` hasta que la misma sesión pruebe código de correo y TOTP, ambos de los últimos 15 minutos:

1. `POST /api/auth/mfa/enroll` con correo y contraseña.
2. `POST /api/auth/recovery` envía el código de 8 dígitos.
3. `POST /api/auth/login` con contraseña, `mfaCode` y `emailCode`.

Después bastan contraseña y `mfaCode`. Así, quien solo conoce la contraseña temporal no se queda con la cuenta: puede registrar una aplicación en el proveedor, pero la autoridad no le da ningún permiso. El correo que vale es el que registró un administrador: si alguien cambiara la dirección en el proveedor, el código recibido ahí no sirve. Cambiar, añadir o restablecer la aplicación exige repetir el paso. La migración [011](../src/Agropecuaria.Cloud.Infrastructure/Migrations/011_admin_factors.sql) guarda qué factores confirmó cada administrador; los existentes lo hacen en su siguiente entrada. Cajeros y consulta no cambian.

Quien pierde su aplicación pide a **otro** administrador `reset-mfa`; nadie puede retirárselo a sí mismo. Las sesiones que esa persona tenía abiertas pierden de inmediato su nivel `aal2` en Cloud.Api.

**Conviene tener dos administradores por negocio.** Si el único pierde su aplicación, solo queda un comando en el servidor, con `pos_owner`: `Cloud.Api --reset-admin-mfa` (en desarrollo, `bash scripts/cloud-dev.sh reset-admin-mfa`). Pide negocio, sucursal y correo de un administrador activo, retira el factor en todos los negocios de esa cuenta y registra la solicitud y su resultado en la auditoría. Quien lo ejecute debe comprobar antes la identidad de la persona por otro medio: después hacen falta la contraseña y el correo para registrar un factor nuevo.

`POST /api/auth/recovery` de la API local responde 202 exista o no la cuenta, también cuando el proveedor limita los envíos repetidos. Quien llame directamente a Supabase Auth con la clave publicable sí puede notar ese límite. Envía un código de 8 dígitos, válido 15 minutos. `recovery/confirm` recibe correo, código, contraseña nueva y, si la cuenta tiene segundo factor, `mfaCode` en la misma petición: el código de correo se gasta aunque falte el otro. La recuperación cierra todas las sesiones de la persona.

## Primer uso y equipos nuevos

`Security.Cli enroll` autentica en línea, descubre las sucursales autorizadas y asigna un `DeviceId` nuevo antes de crear la base local. No toca una base existente ni guarda la contraseña. El registro comercial es un paso posterior y separado, con credencial propia del dispositivo ([ADR 004](database-sync.md)).

El modo de cuentas locales existe solo para pruebas automatizadas y exige dos opciones explícitas. No es un respaldo del login.

## Límites conocidos

- Quien conozca la contraseña temporal puede registrar antes su propia aplicación en el proveedor. No obtiene acceso, pero impide el registro a la persona legítima hasta que otro administrador restablezca su segundo factor y su contraseña.
- El correo es ahora parte de la activación. Quien pierda el acceso a su buzón y a su aplicación necesita al operador del servidor.
- Una caja de una versión anterior no sabe enviar `emailCode`. La primera confirmación se hace desde una caja actualizada; después también puede entrar en la anterior. Falta el campo en la pantalla de WPF.
- Un código TOTP puede repetirse durante unos 90 segundos y Supabase Auth no bloquea por cuenta; hay límites por IP y 20 intentos por minuto en la API local.
- Reutilizar un token de renovación gastado se detecta después de 10 segundos, pero con el formato actual de Supabase Auth no invalida por sí solo el token vigente.
- Invitar a alguien que ya tiene cuenta en otro negocio no está implementado. El modelo lo admite.
- Sin bloqueo por inactividad. La medición del tiempo sin conexión tiene [límites frente a quien administra la PC](offline-session-security.md#lo-que-no-garantiza).
- Falta un remitente SMTP propio, necesario antes de usar cuentas reales.
