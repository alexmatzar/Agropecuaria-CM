# ADR 006 — conciliación de operaciones ya realizadas

**Decisión del 24 de diciembre de 2026**, Sprint 02.1. Amplía [ADR 004](database-sync.md) y no la sustituye. El uso diario, los contratos y los procedimientos están en [conciliación financiera](financial-reconciliation.md).

## Problema

Una caja vende sin conexión. Mientras tanto, un administrador da de baja al cajero. Al volver la red, el centro rechazaba la primera venta y no guardaba nada: la cola de toda la sucursal quedaba detenida sin plazo y nadie podía saber desde la oficina qué se había vendido. Se reprodujo con tres ventas antes de cambiar el código: tres pendientes, `sync_rejected` y ningún rastro central.

La mercadería ya salió y el dinero ya entró. Aceptar todo en silencio borraría una baja legítima; rechazar todo borraría ventas reales.

## Decisión

1. **El centro conserva lo que no puede aceptar.** Guarda el evento original en `cloud_reviews`, fuera de los libros, y responde `409` con un código. Nunca un `2xx`: una caja de una versión anterior lo tomaría por un acuse.
2. **Una persona decide.** Solo un administrador activo de esa sucursal, en línea y con segundo factor de los últimos 15 minutos. Siempre con motivo.
3. **Decidir no cambia el hecho.** El evento entra en los libros con su operador, precio, descuento, pago y hora declarada originales. La aprobación se guarda aparte, en `cloud_review_steps`.
4. **La decisión negativa tampoco borra.** *Contest* registra la venta, porque ocurrió, y deja abierto un seguimiento. No devuelve dinero ni mercadería por su cuenta. Se cierra al referenciar una devolución, anulación o ajuste real posterior, o al explicar por qué no hace falta.
5. **Se respeta el orden de la sucursal.** Los eventos posteriores se conservan en espera y se aplican solos al resolver el anterior.
6. **Lo que no cuadra no se puede aprobar.** Si aplicar el evento contradice los libros, queda `Blocked` y visible, con su causa.

## Por qué se detiene la sucursal y no solo el turno afectado

El libro de una sucursal es una sola cadena: cada venta valida el saldo anterior del producto y la revisión anterior del turno, y el feed que reciben los demás equipos usa un cursor único. Una venta posterior puede vender el mismo saco o cerrar el mismo turno. Aplicarla antes exigiría reescribir después saldos ya publicados.

Se separó entonces la **recepción** de la **aplicación**. La cola se vacía hacia el centro, se ve completa y sigue conservándose; solo los libros esperan. Vender en la caja no se detiene, y otras sucursales y negocios no se enteran.

## Alternativas descartadas

| Alternativa | Motivo |
|---|---|
| Aceptar lo vendido antes de la baja según la hora del equipo | La hora la declara la caja; no prueba nada |
| Aceptar todo y avisar | Convierte una baja en una autorización automática |
| Saltar el evento rechazado | Rompe saldos y secuencia, y oculta una venta |
| Anular automáticamente la venta rechazada | Supone que el dinero y el producto regresaron |
| Reescribir el operador con el administrador que aprueba | Falsifica quién vendió |
| Cola o servicio de mensajes aparte | Otra pieza que operar y una transacción distribuida que no hace falta |

## Consecuencias

- La migración [010](../src/Agropecuaria.Cloud.Infrastructure/Migrations/010_reviews.sql) solo añade tablas. SQLite pasa a v10 con `event_reviews` y `clock_state`.
- Una baja con ventas pendientes necesita a un administrador. Hasta entonces los informes centrales de esa sucursal están incompletos, y `reviews/health` lo muestra.
- El centro guarda dos veces el evento retenido y luego aceptado: en la conciliación y en el inbox. Es el precio de poder demostrar qué se recibió.
- La entrega sigue siendo **al menos una vez**. Lo que no se repite es el efecto.
- Falta la pantalla en WPF. Los contratos y el cliente HTTP ya existen.
