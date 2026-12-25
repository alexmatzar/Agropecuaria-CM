# Recuperación de caja en otra PC

Alcance de pruebas de v2 para una sucursal con un único equipo autorizado para vender. Solo datos ficticios. El servicio de Windows usa Staging. El ensayo completo usa [Supabase local](supabase-local.md) con Auth, PostgreSQL y Storage. Falta ensayar la recuperación de la propia nube: identidades, base y archivos son tres copias distintas y la de PostgreSQL no incluye Storage.

## Qué se puede recuperar

- El historial aceptado por la autoridad central se obtiene por páginas desde el último cursor de la copia. Esto incluye operaciones posteriores a la copia si llegaron al servidor.
- Cada venta pendiente incluida en la copia conserva su identificador original, el recibo, el resultado de la operación, los movimientos, el pago y su posición en el turno.
- Una venta que solo existe en un disco destruido, posterior al último respaldo disponible y nunca recibida por el servidor, **no es recuperable por software**. Si el disco sobrevive, aislarlo, conservarlo y obtener una copia final antes de autorizar el reemplazo. Revisar los folios y los cobros externos si existe una brecha.
- Las operaciones en [conciliación](financial-reconciliation.md) se reconocen por su contenido comercial aunque cambien de equipo: conservan autor, equipo de origen e historial, y la decisión ya tomada se aplica una sola vez. Las que un administrador cerró como perdidas se reabren si aparecen en la copia.
- Una copia en el mismo disco sirve para ciertos errores locales. Para robo o pérdida total se necesita una copia accesible desde otra máquina y la clave de recuperación del origen bajo custodia separada. Probar periódicamente ambas. Un disco conectado permanentemente comparte riesgos con el equipo. Mantener también una copia desconectada o con retención protegida.
- No se respaldan aquí las cuentas del proveedor de identidad, PostgreSQL ni su configuración. Requieren políticas propias, restauración puntual y pruebas. El proceso no fija objetivos de tiempo ni de pérdida máxima de datos.

## Configurar los respaldos

Aplicar primero las migraciones centrales hasta la [011](../src/Agropecuaria.Cloud.Infrastructure/Migrations/011_admin_factors.sql). Al iniciar la versión actual, SQLite se actualiza a v10. Conservar la instalación y copias anteriores. La herramienta de recuperación admite manifiestos autenticados v2 de los esquemas v8, v9 y v10. Tras actualizar, generar y comprobar una copia nueva desde la instalación original. Una copia anterior sin autenticación necesita revisión separada.

El servicio revisa el estado al arrancar y cada cinco minutos. Con cambios escribe una copia completa en `.data/backups/pos-<id>`. Se conservan por defecto las 24 versiones más recientes de este dispositivo. Son versiones, no días. En reposo omite la creación si los indicadores de operaciones, cola, confirmaciones, cursor, auditoría y archivos históricos permanecen iguales. El respaldo se ejecuta fuera de la transacción de venta. Presupuestar espacio para las versiones, el respaldo en curso, la verificación y la base restaurada.

En Windows editar la sección `Backup` de `%ProgramData%\AgropecuariaCM\service.json` como administrador. En desarrollo usar `.data/development.json`. Conservar el resto de las secciones y reiniciar el servicio. Ejemplo con un destino externo ya preparado en Windows.

```json
{
  "Backup": {
    "Enabled": true,
    "IntervalMinutes": 5,
    "Keep": 24,
    "MirrorDirectory": "E:\\RespaldoPOS"
  }
}
```

El intervalo admite 1 a 1440 minutos y la retención 2 a 365 versiones. Omitir `MirrorDirectory` desactiva la segunda ubicación. El destino debe existir, ser absoluto y estar restringido a los custodios y a la cuenta del servicio con permisos de modificación. Evitar enlaces y directorios personales compartidos. En Mac usar una ruta de volumen montado, por ejemplo `/Volumes/RespaldoPOS/caja`. Revisar que se trate del medio correcto antes de conectar. Nunca guardar el archivo de clave en esa carpeta.

El servicio escribe en `AgropecuariaCM-<DeviceId>/pos-<id>`, comprueba la copia y aplica retención por dispositivo. Si falta el medio, conserva el respaldo local e intenta copiar la versión más reciente en el siguiente ciclo. No se envían archivos a proveedores externos por defecto. La rotación identifica paquetes propios por manifiesto autenticado e identidad. Un paquete desconocido, incompleto o con archivos ajenos puede requerir revisión manual.

| Operación con sesión Admin | Resultado |
|---|---|
| `GET /api/admin/backups/status` | Última copia local, pendientes en ella, última versión replicada y código de error |
| `POST /api/admin/backups` sin cuerpo | Fuerza una copia en las rutas configuradas, incluso sin cambios |
| `GET /api/admin/recovery` | Estado de recuperación o `recovery: null` cuando no hay una restauración preparada |

Revisar `lastBackupUtc`, `pendingAtBackup`, `mirrorConfigured`, `lastMirrorUtc` y `errorCode`. Las marcas indican fecha de la versión, no la del último intento. El recuento incluye todos los eventos pendientes, por ejemplo apertura y venta son dos eventos. El estado se reconstruye al arrancar. El servicio registra avisos sin incluir secretos. `MirrorUnavailable` requiere comprobar el medio, espacio, integridad y permisos. `BackupFailed` requiere revisar la copia local. `BackupBlocked` impide sustituir el original mientras se restaura. Un segundo intento concurrente devuelve 409. Un fallo de copia devuelve 503 sin deshacer ventas. No dar por protegido el equipo solo porque responde la API.

Cada paquete terminado contiene `local.secure.db` cifrada mediante SQLite3 Multiple Ciphers, `recovery-envelope.json` con el componente de recuperación y `manifest.json`. El manifiesto contiene metadatos visibles de instalación, fecha, contadores y resúmenes SHA-256. Se autentica con HMAC-SHA-256 y una clave separada derivada por HKDF. No contiene la clave externa. Se comprueban integridad y referencias de SQLite y se excluyen sesiones y credencial del dispositivo. La herramienta toma una copia privada de esos tres archivos para verificar y descarta cualquier WAL o diario aportado. No copiar una base en uso desde el explorador.

## Simulacro de reemplazo

1. Retirar la PC anterior de operación y custodiar el original. Si aún funciona, detener nuevas ventas, obtener un último respaldo y verificarlo. Una PC sin conexión puede desconocer la revocación hasta reconectar. No autorizar dos cajas independientes.
2. Verificar la copia más reciente del equipo que vende con su propia clave externa. Confirmar negocio, sucursal, fecha, último folio y pendientes. No utilizar una réplica de consulta como origen de pendientes.
3. Preparar una instalación **vacía**, cifrada con clave nueva, con los mismos `TenantId`, `StoreId` y moneda y un `DeviceId` nuevo. Antes del primer inicio de sesión o registro, detener el servicio y ejecutar `stage-restore`. La herramienta rechaza otro negocio, reutilizar el equipo, un destino ocupado, claves incorrectas, datos alterados o huecos en el historial. Los datos se incorporan en una transacción. Se conservan los identificadores de los operadores en el historial sin transferir sesiones ni permisos de la PC vieja.
4. Arrancar la instalación nueva con la autoridad central e identidad configuradas, `Sync.Mode=Cloud` y `Sync.Enabled=true`. Iniciar sesión con un administrador conectado. Consultar `GET /api/admin/recovery` y comparar `recovery.recoveryId` con el identificador de la copia verificada. La caja permanece bloqueada.
5. Solo tras comprobar la coincidencia, enviar `POST /api/admin/sync/enroll` con la sesión local del administrador y el identificador real en lugar del marcador.

```json
{"canWrite":true,"replaceWriter":true,"recoveryId":"<id-del-respaldo-verificado>"}
```

6. Esperar a que `recovery.stage` sea `Complete` y `GET /api/sync/status` indique `UpToDate` con cero pendientes. Verificar que `originalPending = alreadyDelivered + requeued`. Comparar recibos, pagos, saldos, existencias y turno abierto con el arqueo físico antes de vender. No volver a cobrar una tarjeta ni repetir una venta para resolver una diferencia. Verificar aparte las [fotos pendientes](product-images.md) en `GET /api/admin/images/status`. Generar y verificar un respaldo de la nueva PC con **su nueva clave**.

### Comandos en Windows

Usar PowerShell elevado y el [MSI de pruebas](windows-service.md). Los nombres de carpetas son ejemplos. Sustituir la ruta por la del paquete completo. Custodiar por separado las claves nueva y anterior. Para una copia manual en el origen usar `& $cli backup 'E:\Exportaciones\copia-nueva' --windows-service`.

```powershell
$bin = Join-Path $env:ProgramFiles 'Agropecuaria CM Backend'
$cli = Join-Path $bin 'security\Agropecuaria.Security.Cli.exe'
$paquete = 'E:\Exportaciones\copia-nueva'
$claveOrigen = 'F:\Custodia\anterior.key'
& $cli verify-backup $paquete $claveOrigen
if ($LASTEXITCODE -ne 0) { throw 'Verificación fallida' }

# Solo en una PC nueva. Usar los GUID de la sucursal validados con su administrador.
$tenant = [Guid](Read-Host 'TenantId')
$store = [Guid](Read-Host 'StoreId')
& (Join-Path $bin 'Provision-Service.ps1') -TenantId $tenant -StoreId $store -RecoveryPath 'G:\Custodia\nueva.key'
Stop-Service Agropecuaria.LocalApi
& $cli stage-restore $paquete $claveOrigen --windows-service
if ($LASTEXITCODE -ne 0) { throw 'Conservar la copia y revisar el destino' }
# Completar la configuración de autoridad HTTPS, identidad y sincronización antes de activar.
Start-Service Agropecuaria.LocalApi
```

Mientras falten una autoridad y un Supabase con HTTPS, Windows permite probar el servicio, la generación y verificación del respaldo. La activación completa se ensaya en desarrollo.

### Comandos de desarrollo en Mac

Para el origen y el destino usar espacios de trabajo independientes, cada uno con su configuración y frase maestra por canal seguro. `scripts/security.sh` usa la carpeta de `AGROPECUARIA_WORKSPACE` y, sin ella, la raíz de su repositorio. En el destino preparar la identidad de la sucursal y la clave nueva antes de la importación.

```bash
# Origen
bash scripts/security.sh backup /Volumes/RespaldoPOS/copia-nueva
bash scripts/security.sh verify-backup /Volumes/RespaldoPOS/copia-nueva /Volumes/Custodia/anterior.key

# Destino limpio, desde el otro espacio de trabajo con su API detenida
bash scripts/security.sh stage-restore /Volumes/RespaldoPOS/copia-nueva /Volumes/Custodia/anterior.key
```

## Qué pasa ante un corte

- `AwaitingAdmin` conserva los eventos pendientes en la base nueva. La autorización es explícita y la autoridad central comprueba los permisos actuales. Si se pierde la respuesta al registro, repetir la misma petición en la misma instalación. Esta conserva su secreto de registro.
- `Comparing` compara en orden los eventos de la copia con el historial del servidor tras retirar al escritor anterior. Un evento recibido cuyo acuse se perdió se reconoce por su contenido exacto y su identificador. No se aplica otra vez a inventario ni a caja. El servidor puede tener eventos posteriores a la copia que sí se aplican.
- `Uploading` vuelve a enviar solo el tramo ausente con los mismos identificadores y la nueva secuencia del dispositivo. La nube valida las operaciones y deduplica los reintentos. La descarga confirma cada evento antes de desbloquear la caja. El saldo pendiente puede llegar a cero antes de completar esta verificación.
- Al reiniciar se reanuda el último avance confirmado en SQLite. Si el historial diverge, cambia el escritor, se rechaza un permiso, falta un acuse comprobable o falla la verificación, mantener la caja bloqueada, revisar auditoría y conservar ambas bases. No borrar la cola, cambiar identificadores, desactivar validaciones ni registrar otro equipo para saltarse el bloqueo. Si se pierde también el destino durante una recuperación, el mismo respaldo queda ligado al registro ya autorizado y requiere intervención administrativa.

## Pruebas repetibles

`bash scripts/check.sh` cubre SQLite y la compilación. `bash scripts/supabase-local.sh test` simula perder el proceso original, importar en otro directorio mediante CLI y activar por HTTP. El ensayo del MSI en un Windows desechable exige que el servicio genere una copia y que su clave externa la verifique. Registrar tiempo de restauración y antigüedad de la copia exterior en simulacros con volúmenes representativos antes de operar con datos reales.
