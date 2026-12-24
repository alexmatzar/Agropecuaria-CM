# Entregas siguientes

## 1. Base técnica — esta entrega

Backend y frontend separados en una solución, funcionamiento local transaccional, cantidades exactas, outbox y demostración automática de recuperación de conexión con receptor local. WPF inicial solo consulta datos y estado. No se migraron todavía las pantallas WinUI existentes.

## 2. Seguridad local y migración de datos

Seguridad backend implementada: SQLite cifrada con clave aleatoria, sobre recuperable, respaldos cifrados, sesiones revocables y auditoría local. Identidad central, segundo factor y roles probados con Supabase local, y dispositivos revocables. Conversor de datos antiguos implementado con informe, convención explícita y copia nueva; ninguna base del cliente se adoptó. Pendientes: conciliar copia del negocio real, WPF login/usuarios y validación Windows de DPAPI, permisos y despliegue.

Login y cambio de cuenta requieren internet; una sesión validada permite continuidad offline hasta 24 horas. La autoridad central conserva cuentas/permisos. El conversor rechaza ambigüedades y concilia unidades, precios y archivo histórico antes de publicar. Revisar la convención contra datos/recuento físico del negocio y definir valoración de costos; no reconstruir ventas textuales automáticamente.

## 3. Operación de caja completa

La API registra compras, ajustes y [turnos de caja con pagos y arqueos](cash.md), además de [descuentos, anulaciones y devoluciones](sale-adjustments.md). Quedan pendientes el carrito WPF, entrada manual/lector sin asumir longitud única, integración de medios de pago externos, pantallas de caja y gestión de permisos, lotes/vencimientos, recibos persistidos e impresión reintentable independiente de la venta. Acordar impuestos y requisitos fiscales antes de implementar facturación.

## 4. Nube real y sincronización bidireccional

Implementado y probado: migraciones SQL verificadas, outbox hacia Cloud.Api/PostgreSQL, dispositivos revocables, inbox y aplicación de eventos en una transacción del servidor, deduplicación y descarga por cursor hacia otra SQLite cifrada. Pruebas de aislamiento, cortes/reanudación automática, duplicados, revocaciones y reemplazo de escritor. Ver ADR 004.

Ya están disponibles el diario de altas, la auditoría central de cambios de cuentas y la [recuperación de respaldos con operaciones pendientes](disaster-recovery.md). Las [fotos de productos](product-images.md) se comprimen y sincronizan en desarrollo. Siguen invitaciones, validación de un proyecto alojado, restauración optimizada para historiales grandes y operación administrada de copias/PITR de PostgreSQL. Mantener una sola autoridad de stock por sucursal hasta diseñar explícitamente múltiples cajas conectadas por LAN.

El Sprint 01 completó en local Supabase Auth, aislamiento por fila, Storage y sincronización adaptativa, y retiró Firebase y Google. Ver [auditoría y riesgos](audits/sprint-01.md) y [validación y CI](audits/sprint-01.1.md). Lo siguiente en la nube es ensayar copias y recuperación de sus tres partes, definir SMTP e invitaciones y, con autorización, validar un proyecto alojado. Ver [presupuesto](cloud-budget.md).

Incluir reportes locales y consolidados y un asistente de lectura para el piloto. Empezar con datos ficticios y respuestas simuladas, sin enviar datos a una API de IA externa.

## 5. Entrega Windows y piloto

Servicio con identidad dedicada/ACL, HTTPS local aprovisionado, instalador firmado que incluya dependencias, actualización que preserve datos y esquema, recuperación de arranque y logs persistentes. Pruebas en Windows limpio, como usuario estándar, sin SDK/Visual Studio, con impresora y lector reales. Ejecutar pilotos con copia de datos y plan de recuperación.

Un solo código fuente y versiones coordinadas. Durante el piloto todos los negocios comparten las mismas funciones, sujetas a permisos y sin cobros recurrentes. Evaluar el modelo comercial después de la aceptación de la tienda.

## Deuda técnica registrada

Lista del responsable del proyecto al aprobar el Sprint 01 para desarrollo local. Nada de esto está implementado; cada punto espera su sprint.

**P0 — Integridad comercial**

- Conciliar las ventas pendientes de un usuario dado de baja, para que la cola de salida no quede detenida sin plazo.
- Mantener correctos la caja y el inventario durante esa conciliación.
- Ensayar la recuperación central de sus tres partes: PostgreSQL, cuentas de Auth y fotos de Storage.

**P1 — Seguridad**

- Impedir que atrasar el reloj alargue la operación sin conexión, y proteger la concesión guardada.
- Limitar peticiones en Cloud.Api.
- Proteger el primer registro del segundo factor, que hoy confía en quien tenga la contraseña temporal.
- Recuperar de forma segura al administrador único más allá del comando de servidor actual.
- Rotar credenciales y observar eventos de seguridad.

**P2 — Rendimiento y mantenimiento**

- Investigar la diferencia entre p95 y p99 de la [confirmación local](sync-performance.md).
- Limpiar con seguridad las fotos remotas huérfanas.
- Reducir el código repetido entre `CloudReplication` y `CloudDirectory`.
- Mantener al día las imágenes Docker del entorno local y su compatibilidad con Supabase alojado.
- Restaurar dependencias en modo bloqueado antes de construir un MSI firmado fuera de GitHub Actions, que ya lo hace.
- Actualizar `SQLite3MC.PCLRaw.bundle` a 2.8.0 en un cambio propio, con prueba de lectura de bases existentes. El [aviso de la versión actual](audits/sprint-01.1.md) no afecta a este proyecto.
