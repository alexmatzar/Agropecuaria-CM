# ADR 004 — SQLite, PostgreSQL, conversión y sincronización

Fecha: 2026-11-01. Actualizado el 24 de diciembre de 2026 con [Supabase local](supabase-local.md): PostgreSQL 17.12, Auth y Storage reales en Docker. Sin proyecto remoto, despliegue ni habilitación de Production.

## Qué cambia en la base

SQLite sigue siendo el motor local. El cambio es su modelo de datos, sus restricciones y cómo se confirma y replica una operación.

| Referencia WinUI | Nuevo backend |
|---|---|
| Cinco tablas creadas con CREATE IF NOT EXISTS | SQLite v10 con 27 tablas de aplicación, migraciones incrementales en transacción |
| Código de barras como identidad del producto | GUID estable y código de barras de texto opcional/único; conserva ceros iniciales |
| Stock NUMERIC ligado a la unidad comprada, sin versión de convención | BIGINT/INTEGER exacto en unidad base; las unidades comerciales se convierten explícitamente |
| Productos vendidos dentro de dos campos de texto | Cabecera de venta, líneas y movimientos relacionados, con cantidades/precios históricos |
| Datos y lógica SQL en ventanas | Persistencia exclusiva del servicio; WPF usa REST |
| Sin registro fiable de entrega a la nube | Outbox local, inbox central, secuencia, acuse persistido y feed por cursor |
| Fotos BLOB mezcladas con catálogo | Legado conservado cifrado; fotos nuevas WebP deduplicadas en SQLite y almacenamiento de objetos |

En los archivos compilados del repositorio original hay tres bases con tablas `productos`, `unidades_venta`, `clientes`, `ventas` y `notificaciones`. Tienen entre cero y dos productos y no representan necesariamente la base del negocio actual. El código más reciente ya multiplica ciertas entradas por un factor de onzas/piezas, mientras los archivos antiguos carecen de un marcador de esa convención. No es seguro interpretar todos los números de la misma forma.

Las migraciones v1 → v10 de la base nueva **no reconvierten stock**: ya estaba en unidad base. La conversión de una base WinUI es un procedimiento separado sobre una copia.

## Esquema local

| Grupo | Tablas |
|---|---|
| Instalación y catálogo | installation, products, product_details, prices |
| Operación transaccional | operations, sales, sale_lines, inventory_documents, inventory_movements, outbox |
| Caja por cajero | cash_shifts, cash_entries, sale_adjustments |
| Caché de identidad y auditoría | operators, sessions, cloud_sessions, security_audit |
| Replicación | replication_state, replication_inbox |
| Recuperación | recovery_state, recovery_events |
| Fotos de catálogo | product_images, image_objects |
| Conservación de legado | legacy_records, legacy_blobs |

```mermaid
erDiagram
    products ||--o| product_details : describe
    products ||--o{ prices : precios
    products ||--o{ sale_lines : participa
    sales ||--|{ sale_lines : contiene
    cash_shifts ||--|{ cash_entries : registra
    sales |o--o| cash_entries : cobro
    sales ||--o{ sale_adjustments : ajustes
    products ||--o{ inventory_movements : movimientos
    operations ||--o| outbox : publica
    operators ||--o{ sessions : sesiones
    sessions ||--o| cloud_sessions : valida
```

Las 25 tablas excluyen tablas internas de SQLite. Los operadores locales son caché de perfiles/permisos; las cuentas centrales no descargan contraseñas ni hashes de contraseña. `operators.firebase_uid` es un nombre histórico: contiene el [principal interno](supabase-migration.md#identificadores).

Peso: millonésimas de libra. Libra = 1,000,000; onza = 62,500; arroba comercial GT = 25,000,000; quintal GT = 100,000,000. Conteo: piezas enteras. Dinero: centavos GTQ, sin punto flotante. El redondeo de ventas nuevas es explícito por línea; la migración rechaza precios antiguos con fracciones de centavo.

## Compras y ajustes

El administrador con sesión vigente puede usar `POST /api/admin/inventory` aunque la nube esté caída. El servicio obtiene el operador desde la sesión. `GET /api/admin/inventory` devuelve al administrador los 100 documentos más recientes en orden de registro local, con sus costos y los saldos por línea. El historial queda bloqueado durante la restauración inicial.

Ejemplo para una compra de un quintal a Q400.00. Sustituir el identificador del producto por el del catálogo y generar un identificador de operación por documento.

```json
{
  "operationId": "dcd60b23-e1d3-4071-8371-84201bca9ec2",
  "kind": "Purchase",
  "supplier": "Finca Norte",
  "reference": "FAC-88",
  "lines": [
    { "productId": "09369892-bd8f-4cbc-9423-9ad985ef82d1", "unit": "Quintal", "quantity": 1, "unitCostMinor": 40000 }
  ]
}
```

- Para compras, el costo por unidad de entrada se expresa en centavos de GTQ. Se redondea cada línea al centavo, con mitades hacia arriba. Los precios de venta se mantienen. La referencia es única por proveedor y sucursal tras recortar espacios externos, normalizar Unicode y convertir a mayúsculas. Usar un identificador estable del proveedor y la referencia completa con serie.
- Para una corrección usar `Increase` o `Decrease`, cantidad positiva y `reason` obligatorio. Omitir proveedor, referencia y costos. No se puede reducir el saldo por debajo de cero.
- Se admiten hasta 100 productos distintos por documento. Se puede comprar por quintal y vender por libra aunque el catálogo solo tenga precio por libra. La unidad debe coincidir con la dimensión del producto.
- Ante pérdida de respuesta, repetir el mismo cuerpo con su `operationId`. Un identificador reutilizado con otro cuerpo o una referencia duplicada devuelve 409. El documento, los movimientos, el saldo, la auditoría, el resultado y el evento se guardan en la misma transacción.
- La migración [004](../src/Agropecuaria.Cloud.Infrastructure/Migrations/004_inventory_documents.sql) incorpora los documentos en PostgreSQL. Actualizar el servidor y las réplicas antes de emitir `InventoryRecorded`. Una versión anterior no reconoce el evento. Guardar una copia cifrada antes de abrir una base v4 con v5.
- PostgreSQL autentica al dispositivo escritor y verifica que el operador indicado conserve el rol Admin activo en la sucursal. Si perdió ese permiso, el centro conserva el evento y espera la [decisión de un administrador](financial-reconciliation.md). Las réplicas recalculan costos y saldos antes de aplicar la página. No se vuelve a emitir el movimiento.
- El costo documentado sirve para consultar compras. La valoración del inventario, cuentas por pagar, pagos al proveedor y facturación fiscal quedan fuera de este flujo.

## Caja y pagos

La [migración 005 de PostgreSQL](../src/Agropecuaria.Cloud.Infrastructure/Migrations/005_cash.sql) se aplica antes de actualizar el servicio local a SQLite v6. Los documentos anteriores se conservan con su formato original. Ver [permisos, conciliación, versión del contrato y despliegue](cash.md).

SQLite v7 y la [migración 006](../src/Agropecuaria.Cloud.Infrastructure/Migrations/006_sale_adjustments.sql) incorporan el límite individual del cajero, los términos del descuento y los ajustes contra el recibo. `cloud_sale_adjustments` enlaza cada ajuste a la venta y al movimiento de caja autorizado. El servidor y las réplicas reconstruyen los importes con los precios históricos. Ver [contrato de descuentos y devoluciones](sale-adjustments.md).

## PostgreSQL y migraciones SQL

Cloud.Api mantiene identidad y negocio en módulos del mismo proceso. PostgreSQL conserva:

- cloud_stores y cloud_memberships: alcance y permisos.
- cloud_devices y cloud_device_audit: credenciales, revocaciones y reemplazos.
- cloud_replication y cloud_events: cursor, inbox de deduplicación y eventos originales.
- cloud_products, cloud_prices, cloud_sales, cloud_sale_lines y cloud_inventory_movements: proyecciones relacionales.
- cloud_cash_shifts y cloud_cash_entries registran turnos y movimientos por negocio y sucursal.
- cloud_legacy_records: archivo histórico textual convertido.
- cloud_schema_migrations: versión, hash SHA-256 y fecha.

DDL revisable en [001_identity.sql](../src/Agropecuaria.Cloud.Infrastructure/Migrations/001_identity.sql) y [002_replication.sql](../src/Agropecuaria.Cloud.Infrastructure/Migrations/002_replication.sql). Se aplican bajo lock de migración y una transacción. Una migración aplicada cuyo hash cambia provoca un rechazo; añadir otra versión para cambios posteriores.

La migración [003_account_provisioning.sql](../src/Agropecuaria.Cloud.Infrastructure/Migrations/003_account_provisioning.sql) añade el diario de alta de cuentas y auditoría central, sin modificar las versiones aplicadas anteriores.

La migración [009_isolation.sql](../src/Agropecuaria.Cloud.Infrastructure/Migrations/009_isolation.sql) añade la seguridad por fila, los permisos de `pos_app` y el vínculo `(emisor, sujeto) → principal`. La [010](../src/Agropecuaria.Cloud.Infrastructure/Migrations/010_reviews.sql) añade la [conciliación](financial-reconciliation.md) y la [011](../src/Agropecuaria.Cloud.Infrastructure/Migrations/011_admin_factors.sql), los segundos factores confirmados de cada administrador. Las migraciones se aplican con `--migrate` y `pos_owner`; el arranque ordinario solo comprueba que estén completas.

Las claves y consultas incluyen negocio y sucursal. Las transacciones de recepción serializan modificaciones de una sucursal mediante un lock de su fila, sin bloquear todos los negocios en una misma cola. Las pruebas verifican aislamiento y concurrencia contra PostgreSQL real. Un despliegue debe configurar además TLS, respaldos/PITR y observabilidad.

## Protocolo de sincronización

1. Una venta confirma líneas, stock, pago, movimientos, resultado idempotente y outbox en una única transacción SQLite. No espera a PostgreSQL.
2. El trabajador se autentica con una credencial de dispositivo independiente de la sesión del operador.
3. PostgreSQL verifica dispositivo activo y escritor, alcance, versión, secuencia y contenido. El ID de negocio enviado en JSON no concede permisos.
4. En una transacción guarda inbox/evento, aplica catálogo o venta, escribe movimientos y avanza secuencia/cursor.
5. Solo después del commit devuelve el EventId. Si el acuse se pierde, el reenvío exacto devuelve el mismo acuse; un contenido diferente bajo ese ID se rechaza. Un evento bien formado que el centro no puede aceptar por sí solo se conserva y se responde `409`, sin acuse ([ADR 006](adr-006-financial-reconciliation.md)).
6. La descarga entrega páginas ordenadas con cursor por sucursal. SQLite aplica datos, inbox y cursor juntos; un error revierte toda la página.
7. Un evento propio ya existente se compara con el original y se confirma sin volver a descontar. Un evento descargado nunca genera outbox de regreso.

Se admiten ProductRegistered, InventoryRecorded, CashOpened, SalePaid, CashCounted, CashMoved, CashClosed, SaleVoided, SaleReturned y LegacyRecordArchived. SaleCompleted se reserva para el historial anterior a caja. El precio, nombre, cantidad y total de las ventas se concilian contra el catálogo precedente. No se usan snapshots sumados ni “el último gana” para inventario.

Los eventos nuevos conservan el hash de la solicitud para recuperar su resultado idempotente. Eventos anteriores sin ese hash conservan su efecto e identificador, pero un reintento de comando restaurado requiere conciliación y responde conflicto, en vez de volver a vender.

### Cuándo se comunica

- **Al confirmar un cambio** el commit despierta al trabajador; no espera al siguiente ciclo.
- **En reposo** hace una sola consulta autenticada cada 60 a 66 segundos. Esa misma consulta detecta la revocación del dispositivo y anuncia cambios de permisos.
- **Con trabajo** vacía la cola y todas las páginas disponibles en un ciclo. Nunca hay dos ciclos a la vez.
- **Ante un fallo** espera de forma exponencial con variación aleatoria, hasta alrededor de un minuto. Respeta `Retry-After`. Una venta nueva no acorta esa espera; la recuperación de la red del sistema sí, salvo que el servidor haya pedido tiempo.
- **Si se pierde la señal** de despertar, el ciclo de reposo la suple.

La renovación de identidad es independiente de este ciclo. [Mediciones](sync-performance.md).

La entrega es **al menos una vez**. Los efectos no se duplican porque evento, inbox y proyección se confirman juntos.

El trabajador reintenta automáticamente, con espera creciente. Un rechazo de protocolo o credencial, una operación en revisión y un [límite de solicitudes](rate-limiting.md) se distinguen de la falta de conexión por su [código](financial-reconciliation.md#códigos); ninguno elimina pendientes. Si detecta revocación del dispositivo, bloquea nuevas escrituras locales.

## Autoridad de inventario y restauración

Una sucursal tiene **un solo escritor activo**. Más cajas deberán hablar con ese servicio por una LAN protegida en una entrega posterior. Los otros dispositivos de esta entrega son réplicas de consulta.

El registro requiere Admin online y una credencial aleatoria de 32 bytes. El secreto se prepara dentro de SQLite cifrada antes de llamar al servidor; PostgreSQL guarda solo su hash. Un registro cuyo acuse se pierde se puede reintentar con el mismo secreto, sin generar una segunda autoridad. Durante el registro pendiente no se permiten ventas.

`POST /api/admin/sync/enroll`:

```json
{ "canWrite": true, "replaceWriter": false }
```

Para una réplica vacía usar canWrite=false. Reemplazar escritor exige replaceWriter=true, revoca al anterior y queda auditado. No reanima un dispositivo previamente revocado.

Una instalación nueva con datos centrales comienza sin autoridad de venta y descarga el historial. Productos y ventas responden 409 mientras el inventario sea parcial; al alcanzar el cursor anunciado se habilita consulta y, si corresponde, escritura. Nunca se mezclan automáticamente una instalación con datos propios y otra historia ya existente en nube.

Un equipo desconectado no puede enterarse inmediatamente de su reemplazo. Al reconectar, su credencial se rechaza y conserva sus pendientes para conciliación. Antes de reemplazar físicamente una caja hay que revisar o recuperar sus operaciones no enviadas. Ningún login recupera información que jamás salió del disco perdido.

SQLite v8 y la [migración 007](../src/Agropecuaria.Cloud.Infrastructure/Migrations/007_recovery.sql) habilitan la [recuperación con pendientes](disaster-recovery.md). La copia carece de sesiones y credencial. Se importa en un equipo nuevo de la misma sucursal. El registro administrativo comprueba el cursor y la secuencia del escritor bajo el bloqueo de sucursal. Una vez retirado el escritor anterior, se compara el historial y solo se reenvían los eventos ausentes con su identificador original. Las ventas permanecen bloqueadas hasta conciliar todos los eventos.

## Conversión del legado

Se prepara una copia consistente de la base antigua mediante backup de SQLite o con el sistema cerrado y WAL consolidado. El conversor abre el origen en modo lectura y rechaza WAL activo. No usar como origen una copia incompleta del .db mientras la aplicación escribe.

```bash
mkdir -p .data/migration
bash scripts/security.sh legacy-plan /ruta/copia-antigua.db .data/migration/plan-sin-convencion.json Unspecified
```

Unspecified genera errores de convención que deben resolverse, con salida 3. Las selecciones disponibles son:

| Convención | Significado del stock antiguo |
|---|---|
| PurchasedUnit | La cantidad está expresada en unidad_comprada: 5 quintales = 500 lb |
| AtomicOunceOrPiece | El peso ya está en onzas y el conteo en piezas: 8,000 onzas = 500 lb |

Por ejemplo, 0.77 quintales bajo PurchasedUnit son 77 lb exactas. No elegir una convención solo porque el número parezca pequeño o grande: contrastar versión del programa, registros y conteo físico.

Tras confirmar PurchasedUnit, el comando sería:

```bash
bash scripts/security.sh legacy-plan /ruta/copia-antigua.db .data/migration/plan-revisable.json PurchasedUnit
```

Si la base mezcla convenciones, pasar un quinto argumento con un JSON de selección por código de barras. Los códigos no incluidos usan la convención general:

```json
{ "001234567890": "AtomicOunceOrPiece" }
```

El informe contiene hash del archivo, cantidades originales/convertidas, precios, metadatos, conteos, total histórico y errores/advertencias. Unidades desconocidas, relaciones inválidas, importes ambiguos y duplicados bloquean la conversión. Los informes contienen datos comerciales: guardarlos fuera de Git, preferiblemente en .data.

Con claves ya preparadas y la frase maestra suministrada de forma segura al proceso:

```bash
bash scripts/security.sh legacy-import /ruta/copia-antigua.db .data/conversion-revisada .data/migration/plan-revisable.json
```

El destino debe ser una carpeta nueva. Se comprueba que origen e informe sigan coincidiendo; se construye una base temporal cifrada, se verifican integridad, relaciones, existencias y archivos históricos y se publica una copia nueva. No adopta ni reemplaza automáticamente la instalación actual.

La carpeta completa contiene local.secure.db, installation.json, recovery-envelope.json y manifest.json. El material externo de recuperación no se copia. La ausencia de manifiesto indica una operación incompleta.

Se conservan códigos con ceros iniciales, tipo, marca, descripción y precios. Clientes, ventas, notificaciones y valores originales se archivan sin reinterpretar su estructura. Las ventas antiguas no aparecen como ventas nuevas ni vuelven a descontar stock. El costo original se conserva: antes de calcular valoración/margen hay que conciliar si representaba costo total, por unidad comprada o por unidad base.

Las fotos se conservan en legacy_blobs cifrada con sus hashes y referencias. El evento histórico contiene la referencia, no el binario. Para las nuevas [imágenes de productos](product-images.md), SQLite v9 y la migración 008 separan vínculos y contenido. El archivo de fotos legacy requiere conservar el respaldo original.

Las tres bases archivadas del repositorio permanecen intactas. No se importó automáticamente ninguna ni se utilizó información del cliente como datos de prueba.

## Desarrollo y verificación

```bash
bash scripts/check.sh
bash scripts/supabase-local.sh --test start
bash scripts/supabase-local.sh test
```

Cada prueba de base usa un esquema temporal propio y lo elimina al terminar. Las de integración arrancan Cloud.Api y LocalApi como procesos separados. Para probar a mano seguir la [guía local](supabase-local.md). GitHub Actions ejecuta el backend y la integración en Linux y otro trabajo valida Windows/WPF.

## Límites pendientes

Despliegue de [Supabase](cloud-supabase.md) alojado, TLS y permisos Windows, KMS/cifrado en reposo del servicio administrado, invitación de cuentas existentes, auditoría operativa completa, copias/PITR de PostgreSQL ensayadas y snapshots de restauración para historiales grandes. La auditoría central de cuentas y el diario recuperable de altas ya están implementados y probados; ver [criterios de avance](backend-readiness.md).

No hay aún edición remota de catálogo, lotes, facturación, caja WPF o instalación/impresión Windows. PostgreSQL del contenedor es un entorno de desarrollo, sin promesa de alta disponibilidad o seguridad de producción.

Referencias: [locks PostgreSQL](https://www.postgresql.org/docs/18/explicit-locking.html), [construcción local](https://www.postgresql.org/docs/18/install-make.html), [autenticación SCRAM](https://www.postgresql.org/docs/18/auth-password.html), [SQLite Backup API](https://www.sqlite.org/backup.html).
