# Estado del backend MVP

Alcance del MVP. primer POS de una tienda, una autoridad de inventario, operación offline y réplica central. No representa un SaaS mundial terminado.

El recuento anterior de 22 de 24 correspondía a la integración emulada. Con la elección de [Supabase](cloud-supabase.md) se reabren la integración de identidad y la de objetos. Las pruebas locales de reglas de negocio siguen vigentes. Recalcular el avance después de probar los adaptadores nuevos. Reportes e IA tienen su propia aceptación pendiente en el piloto.

| # | Criterio | Estado |
|---|---|---|
| 1 | Capas y contratos sin acceso a DB desde WPF | Verificado |
| 2 | Unidades comerciales y dinero exactos | Verificado |
| 3 | Catálogo, precios y entrada inicial | Verificado |
| 4 | Códigos de barras y metadatos | Verificado |
| 5 | Venta, líneas y recibo persistidos | Verificado |
| 6 | Movimientos y descuento transaccional | Verificado |
| 7 | Operaciones idempotentes y reintentos | Verificado |
| 8 | SQLite cifrada, sobre y recuperación de claves | Verificado |
| 9 | Supabase Auth y permisos centrales | Pendiente de integrar y probar. Regresión histórica con emulador Firebase |
| 10 | Sesión offline limitada y revocación al reconectar | Verificado |
| 11 | Alta de cuentas recuperable y auditoría central | Implementado y probado |
| 12 | Aislamiento entre negocios y sucursales | Verificado |
| 13 | Dispositivo revocable y un escritor | Verificado |
| 14 | Outbox/inbox y reanudación automática | Verificado |
| 15 | Descarga y reconstrucción de datos enviados | Verificado |
| 16 | Conversión de legado con informe y conciliación | Verificado con datos ficticios |
| 17 | Snapshot consistente y cifrado sin clonar sesiones | Verificado |
| 18 | [Imágenes con almacenamiento y sincronización](product-images.md) | Verificado en almacenamiento local. Pendiente Supabase Storage |
| 19 | Servicio Windows con TLS, ACL e identidad validados | Verificado en Windows Staging con renovación TLS y permisos restringidos |
| 20 | Supabase, API y PostgreSQL desplegados y protegidos | Pendiente |
| 21 | [Respaldos automáticos y recuperación de ventas no enviadas](disaster-recovery.md) | Implementado con pruebas de reintentos, acuses perdidos, reanudación y conciliación |
| 22 | [Compras, reabastecimiento y ajustes autorizados](database-sync.md#compras-y-ajustes) | Implementado con pruebas de stock, permisos y réplica |
| 23 | [Pagos y caja](cash.md), [descuentos, anulaciones y devoluciones](sale-adjustments.md) | Implementado con límites por cajero, permisos, reembolsos por medio de pago y réplica |
| 24 | Instalación/actualización y aceptación en Windows limpio | Ensayo automatizado con firma de prueba. Pendientes firma comercial y aceptación en PC física |

El porcentaje corresponde al backend MVP de esta lista. La UI, impresión, hardware, requisitos fiscales y la plataforma comercial SaaS requieren su propia aceptación. No se trasladan automáticamente a este porcentaje.

## Alta de cuentas y auditoría en el laboratorio histórico

La migración SQL 003 añade cloud_user_provisioning y cloud_account_audit. Cada alta online requiere OperationId. Se reserva el intento y un UID determinista por negocio/sucursal/operación antes de llamar a Firebase.

Si Firebase creó la identidad y se pierde la respuesta, el reintento reconoce ese UID y completa la membresía una sola vez. Revalida al administrador antes del commit; una revocación durante la llamada impide conceder acceso. Una identidad ya existente con otro UID requiere un flujo de invitación pendiente: no se adopta ni se cambia su contraseña.

El diario guarda identificadores, metadatos y resultado, no contraseña ni hash derivado de ella. Una contraseña temporal se utiliza solo para el primer alta real del proveedor; cambiarla en un reintento no restablece una identidad existente. Para eso se usa el endpoint explícito de reset.

Altas, cambios de rol/estado y operaciones de contraseña quedan auditados. GET /api/admin/cloud-audit consulta esa auditoría online con permisos centrales de Admin; GET /api/admin/audit conserva la auditoría local.

## Pendientes externos

El siguiente paso de nube se realiza localmente según [ADR 005](cloud-supabase.md). Región, gestión de secretos, restauración, SMTP y presupuesto necesitan validación antes de un piloto remoto. El diseño de Supabase aún no habilita una instalación comercial.

No habilitar Production para ocultar pendientes de TLS/ACL o despliegue. Las pruebas de DPAPI CurrentUser en un runner Windows verifican esa cuenta, no una identidad de servicio dedicada en la laptop del cliente.

## Preparación Windows

El criterio 19 cubre la identidad de servicio, TLS local, ACL, DPAPI y renovación en Windows de pruebas. El criterio 24 conserva la aceptación física y los requisitos de distribución. Revisar [el procedimiento de actualización y recuperación](windows-updates.md) antes de instalar.
