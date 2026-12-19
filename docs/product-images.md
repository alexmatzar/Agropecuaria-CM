# Imágenes del catálogo

Cada producto tiene una foto principal opcional. La API local admite alta, reemplazo, consulta y desvinculación. La caja puede consultar las fotos ya descargadas durante una caída de internet. Todavía no hay pantalla WPF de edición. Las fotos WinUI guardadas en `legacy_blobs` siguen siendo archivo histórico, sin asociación automática a productos nuevos.

## Contrato HTTP local

Usar el token local de una sesión vigente en la cabecera de autorización. El cliente .NET incluye `SetProductImageAsync`, `RemoveProductImageAsync`, `GetProductImageAsync` y `GetImageStatusAsync`.

| Operación | Permiso | Resultado |
|---|---|---|
| `PUT /api/admin/products/{productId}/image?operationId={guid}` | Admin en el equipo escritor | Guarda los bytes normalizados y devuelve el identificador del contenido |
| `DELETE /api/admin/products/{productId}/image?operationId={guid}` | Admin en el equipo escritor | Desvincula la foto |
| `GET /api/products/{productId}/image` | Sesión habilitada | Devuelve WebP o 404 si no hay foto local disponible |
| `GET /api/admin/images/status` | Admin | Estado, objetos pendientes de subida y objetos pendientes de descarga |

Enviar el archivo binario directamente con longitud conocida y `Content-Type` igual a `image/jpeg`, `image/png` o `image/webp`. Cada modificación usa un GUID nuevo. Ante una respuesta perdida, repetir la misma petición con el mismo GUID. Se mantiene el resultado de la primera transacción. Reutilizar un GUID con otro producto, operador o contenido normalizado devuelve 409.

El límite de entrada es 8 MiB, 20 millones de píxeles y 8192 píxeles por lado. Una entrada inválida devuelve 400, la ausencia de longitud 411, un cuerpo demasiado grande 413, un tipo no admitido 415 y la saturación de la compresión 429. El aumento de tamaño se aplica solo a la carga de imágenes. La API exige permiso antes de leer el cuerpo. El servicio vuelve a comprobar sesión, permiso y autoridad de escritura dentro de la transacción.

## Compresión y espacio

SkiaSharp verifica el formato y decodifica los píxeles. La copia aplica la orientación, conserva la proporción, evita ampliar fotos pequeñas y descarta los metadatos de origen. Se rechazan animaciones y no se admiten SVG ni URLs remotas. La compresión ocurre antes de abrir la transacción SQLite. Hay una conversión simultánea por servicio local.

La primera versión se intenta con 1024 píxeles de lado mayor y calidad 78. Si supera 160 KiB se prueban tamaños y calidades decrecientes hasta 320 y calidad 45. Se conserva la primera que cumple el límite. El original no se almacena. Una imagen muy pequeña o ya optimizada puede ocupar más al convertirla.

Se usa SHA-256 sobre el WebP final. Dos archivos con idéntico resultado comparten un solo objeto por negocio y sucursal. Fotos visualmente parecidas pueden tener bytes distintos. Mil fotos distintas ocuparían como máximo aproximadamente 156,25 MiB de contenido comprimido, más índices, páginas de SQLite y respaldos. Cada respaldo completo también incluye los bytes locales. Dimensionar la retención en función del catálogo real.

## Sincronización y recuperación

1. SQLite v9 guarda el WebP en `image_objects` y el vínculo en `product_images`. El vínculo, la operación idempotente, auditoría y el evento `ProductImageChanged` se confirman juntos. Los eventos contienen identificadores y hash. El catálogo y las ventas no transportan el binario.
2. PostgreSQL aplica la [migración 008](../src/Agropecuaria.Cloud.Infrastructure/Migrations/008_product_images.sql). La autoridad comprueba el equipo escritor, producto, negocio, sucursal y que el operador siga siendo administrador. Una discrepancia de permisos en este evento requiere conciliación como los demás eventos comerciales.
3. Cuando la descarga del diario confirma el vínculo, un trabajador independiente transfiere los bytes. La API de objetos exige la credencial de dispositivo y una referencia vigente en su sucursal. Solo el escritor puede subir. Los equipos de consulta pueden descargar.
4. La subida comprueba primero la existencia por hash. El servidor valida tamaño, hash, estructura y decodificación. La escritura condicional impide sobrescribir el mismo objeto durante reintentos concurrentes. El cliente comprueba la confirmación o la coincidencia del objeto antes de marcarlo como entregado. Una descarga se valida antes de incorporarla a SQLite.
5. La cola se reconstruye desde los objetos pendientes en SQLite tras reiniciar. Un vínculo remoto cuyo objeto aún no llegó queda en espera. El trabajador procesa hasta ocho objetos por ciclo y difiere reintentos. El estado comercial puede indicar `UpToDate` mientras quedan imágenes pendientes. Comprobar también `/api/admin/images/status`.
6. Al reemplazar o quitar la foto se elimina el contenido local cuando desaparece su último vínculo. La API central retira el acceso al objeto al perder su última referencia. El objeto físico remoto queda reservado hasta implementar una limpieza con período de gracia y revisión de respaldos. No configurar borrado automático por antigüedad sobre objetos vigentes.

Los respaldos v2 del esquema v8 siguen siendo legibles. Los de v9 incluyen fotos, vínculos y estado de entrega. Una foto pendiente que nunca llegó al servidor depende de una copia disponible en otra ubicación para sobrevivir a la pérdida total del equipo. Al restaurar, la transferencia se reanuda después de la conciliación de la instalación. Ver [procedimiento de recuperación](disaster-recovery.md).

## Configuración y pruebas

Actualizar primero la autoridad central y luego todas las terminales antes de emitir el nuevo tipo de evento. Los clientes viejos no lo reconocen. Hacer respaldo previo.

- En desarrollo con PostgreSQL y Auth Emulator, la autoridad usa un directorio de objetos privado de pruebas junto al archivo indicado por `Cloud:DevelopmentDatabase`. Su valor predeterminado ubica los objetos en `.data/image-objects`. Las pruebas usan directorios temporales. El emulador rechaza un bucket real.
- El adaptador de Google Cloud Storage se selecciona en el servidor mediante `Images__Bucket` con el nombre del bucket y credenciales de aplicación del entorno. Usar almacenamiento privado y una identidad limitada a leer y crear objetos, sin permisos de sobrescritura ni borrado. Antes de habilitar un entorno real revisar ubicación, cuotas, costos y acceso. Mantener una ubicación estable o migrar y verificar los objetos antes de cambiarla. No hay credenciales de Google Cloud Storage en WPF ni en el POS. Production continúa bloqueado.
- La terminal usa `Sync.Mode=Cloud`, `Sync.Enabled=true`, autoridad configurada y un dispositivo registrado. Las pruebas con `bash scripts/check.sh` comprueban compresión, seguridad, deduplicación, respuesta perdida, restauración y el adaptador Google con cliente simulado. Con PostgreSQL y Auth Emulator, `bash scripts/cloud-dev.sh test-postgres` cubre desconexión, venta, reconexión y descarga en una segunda instalación. No se ha probado un bucket real.

Referencias de implementación en [precondiciones de creación de Google Cloud Storage](https://cloud.google.com/storage/docs/request-preconditions) y [controles de carga de archivos de OWASP](https://cheatsheetseries.owasp.org/cheatsheets/File_Upload_Cheat_Sheet.html).
