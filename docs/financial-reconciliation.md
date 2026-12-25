# Conciliación financiera

Qué pasa con una operación que ya ocurrió en la tienda y que el centro no puede aceptar sola. La decisión y sus alternativas están en [ADR 006](adr-006-financial-reconciliation.md).

## Recorrido

```mermaid
flowchart LR
  V[Venta en la caja] -->|una transacción| S[(SQLite: venta, pago,\nmovimientos y outbox)]
  S --> E{¿El centro puede\naceptarla sola?}
  E -->|Sí| L[(Libros centrales)]
  E -->|No, 409| C[(cloud_reviews:\noriginal conservado)]
  C --> A[Administrador en línea\ncon segundo factor reciente]
  A -->|Regularize o Contest| L
  L -->|acuse guardado| S
  C -->|no cuadra| B[Blocked: intervención]
```

La venta en la caja nunca espera al centro. El outbox se marca entregado **solo** cuando el evento está en los libros; recibirlo para revisión no cuenta.

## Lo que ve cada parte

En la caja, `GET /api/sync/operations`:

| Estado | Significado |
|---|---|
| `Local` | Confirmada en la caja. El centro aún no la tiene |
| `Received` | Recibida y conservada. Espera a una anterior o a que la decisión se aplique. **No es un acuse** |
| `RequiresReview` | Necesita la decisión de un administrador |
| `Blocked` | No concilia. Ninguna decisión la puede aplicar |
| `Accepted` | En los libros por el camino normal |
| `Regularized`, `Contested` | En los libros por decisión de una persona |

En el centro, la conciliación recorre:

```mermaid
stateDiagram-v2
  [*] --> RequiresReview: permiso retirado o reducido
  [*] --> Waiting: hay una anterior sin resolver
  [*] --> Blocked: no cuadra
  Waiting --> Accepted: llega su turno y todo es válido
  Waiting --> RequiresReview
  Waiting --> Blocked
  RequiresReview --> Accepted: el permiso se restituyó
  RequiresReview --> Decided: Regularize o Contest
  Decided --> Regularized: aplicada
  Decided --> Contested: aplicada con seguimiento
  Decided --> Blocked: no cuadra al aplicarla
  Blocked --> Accepted: la causa desapareció
  Contested --> Compensated: Close con referencia
  Contested --> Closed: Close con motivo
  RequiresReview --> Closed: equipo reemplazado
```

`Waiting`, `RequiresReview`, `Decided` y `Blocked` son estados **abiertos**: el evento no tiene ningún efecto sobre existencias, caja o ventas centrales.

## Reglas que no cambian

- El evento original no se modifica. El rol de la API no tiene permiso para borrarlo ni para alterar su contenido, tampoco el historial.
- El operador original, el precio, el descuento y la hora declarada se conservan. La hora del equipo se muestra como dato, nunca como prueba.
- Una baja nunca se interpreta como autorización. No hay aprobación automática de ventas de una persona revocada.
- Un evento entra en los libros una sola vez, con sus líneas, pago y movimientos en la misma transacción.
- No se salta ninguna secuencia.
- Una decisión sobre un evento posterior espera (`Decided`) a que se resuelvan los anteriores.
- Una referencia compensatoria solo sirve para una conciliación.

## Códigos

Los programas comparan `code`, nunca el texto. Los de conciliación llegan con `409`, el estado en `review` y la causa en `reason`.

| Situación | Código | Efecto en la caja |
|---|---|---|
| Sin conexión | `no_internet`, `authority_unavailable` | Reintenta, sigue vendiendo |
| Fallo temporal del servidor | `503`, `504` y otros `5xx` | Reintenta, sigue vendiendo |
| Límite de solicitudes | `rate_limited` | Espera `Retry-After`. Ni cierra sesión ni pierde ventas |
| Ya aceptada | `200` con el acuse original | Marca entregada |
| Requiere decisión | `review_required` | Conserva y espera |
| Espera a otra o su aplicación | `review_waiting` | Conserva y espera |
| Persona dada de baja | `operator_revoked` | Causa de `review_required` |
| Contraseña temporal sin cambiar | `password_change_pending` | Causa de `review_required` |
| Rol cambiado | `role_changed` | Causa de `review_required` |
| Descuento por encima del límite actual | `discount_limit` | Causa de `review_required` |
| Persona que nunca perteneció a la sucursal | `operator_unknown` | `Blocked` |
| No cuadra con los libros | `ledger_mismatch` | `Blocked` |
| Falta un evento o se reutilizó una secuencia | `sequence_conflict` | Se detiene el envío |
| Mismo identificador con otro contenido | `content_mismatch` | Se detiene el envío. El intento queda registrado |
| Evento más nuevo que el servidor | `unsupported_event` | Se detiene hasta actualizar el servidor |
| Dispositivo revocado | `device_revoked` | Bloquea la escritura local |
| Escritor reemplazado | `writer_replaced` | Bloquea la escritura local |
| Decisión ya tomada por otra persona | `already_resolved` | Actualizar la lista |

Un `401` o `403` sin la marca de la autoridad es un intermediario: cuenta como caída.

## Uso para un administrador

Falta la pantalla en WPF. Mientras tanto, con una sesión Admin en la API local:

| Ruta local | Uso |
|---|---|
| `GET /api/admin/reviews?all=false&after=0` | Hasta 100 operaciones abiertas o con seguimiento. `next` da la página siguiente; `all=true` incluye las terminadas |
| `GET /api/admin/reviews/health` | Abiertas, por decidir, bloqueadas, disputadas, la más antigua y la última aceptación |
| `POST /api/admin/reviews/decisions` | Registra una decisión, hasta 100 operaciones: una página |
| `GET /api/sync/health` | Pendientes de este equipo, cuántas están en revisión, la más antigua y ciclos fallidos seguidos |
| `GET /api/sync/operations` | Estado real de cada operación de este equipo |

Cada operación muestra causa explicada, importe y moneda, productos, pago o reembolso, turno, operador original, cuándo cambió su permiso, equipo de origen, de qué evento depende, a cuántos detiene y su historial.

```json
{
  "operationId": "3f6d0a0e-6f0c-4a53-9c55-0a3a6f4f1f10",
  "action": "Regularize",
  "eventIds": ["5b0c1f0e-7f0b-4b3e-8a51-1b8d1c3f2a77"],
  "reason": "Ventas del turno de la tarde verificadas contra el arqueo",
  "referenceEventId": null
}
```

| Acción | Cuándo | Resultado |
|---|---|---|
| `Examine` | Se empezó a revisar y se quiere dejar nota | Solo historial |
| `Regularize` | La operación ocurrió y se acepta | Entra en los libros con sus datos originales |
| `Contest` | Ocurrió, pero se cuestiona | Entra en los libros y queda con seguimiento. **No mueve dinero ni producto** |
| `Close` | El seguimiento terminó, o el evento se perdió con un equipo reemplazado | Con `referenceEventId`, `Compensated`; sin él, `Closed` con motivo |

`referenceEventId` debe ser una devolución o anulación de la misma venta, un movimiento de caja o un ajuste de inventario, posterior y ya aceptado. El sistema comprueba que existe y es de esa venta; no comprueba que el importe la cubra entera, porque una compensación parcial es legítima. Esa revisión es de la persona.

Cada decisión lleva su `operationId`. Si se pierde la respuesta, repetir el mismo cuerpo devuelve el resultado guardado, sin efectos nuevos. Otro cuerpo con ese identificador es un conflicto. Si dos administradores deciden a la vez, gana uno y el otro recibe `already_resolved`.

### Procedimiento

1. Leer `reviews/health`. Si `blocked` es mayor que cero, empezar por ahí.
2. Revisar la lista en orden. Comparar con el arqueo del turno, los comprobantes de tarjeta y el conteo físico.
3. Decidir. Si se cuestiona una venta, usar `Contest`: conserva el hecho.
4. Si de verdad se devuelve dinero o producto, registrar la devolución en la caja y cerrar con su referencia.
5. Confirmar que la caja queda sin pendientes y que los turnos coinciden.

### Cuando queda bloqueada

`Blocked` significa que aplicar el evento contradice los libros, o que su autor no existe en la sucursal. No hay acción que lo fuerce, porque sería inventar existencias o dinero. Se conserva, detiene los libros centrales de esa sucursal y requiere revisar la causa. La caja sigue vendiendo. No borrar el pendiente ni editar las bases a mano.

Los casos conocidos son una base alterada fuera del programa y una restauración incoherente. En las pruebas hubo que fabricarlos.

## Fallos y recuperación

| Fallo | Qué ocurre |
|---|---|
| Se pierde la respuesta después del commit | El reenvío devuelve el acuse original, aunque el cajero ya esté de baja |
| Se reinicia Cloud.Api o la caja | Todo está en PostgreSQL y SQLite; nada depende de la memoria |
| Se restaura un respaldo en otra PC | El evento se reconoce por su contenido comercial. Cambia su lugar en la cola; el equipo de origen, el autor y las decisiones se conservan |
| El equipo se perdió con eventos en revisión | Un administrador puede cerrarlos con motivo. Si después aparecen en una copia, se reabren |
| Se restituye el permiso | La cola se aplica sola en el siguiente ciclo, sin decisión, y queda anotado |

## Compatibilidad

- Aplicar primero la migración 010 en PostgreSQL y actualizar Cloud.Api. Después, las cajas. SQLite pasa sola a v10.
- **Caja anterior con servidor nuevo:** recibe `409`, lo trata como rechazo y conserva sus pendientes. Entrega y desbloquea de una en una.
- **Caja nueva con servidor anterior:** sin código conocido, informa `sync_rejected` y conserva.
- Una caja v10 no vuelve a una versión anterior. Usar un respaldo previo.

## Auditoría

`cloud_review_steps` guarda cada paso con acción, persona, motivo, código, operación, referencia y hora del servidor. `cloud_account_audit` añade la decisión, los intentos repetidos (`ReviewRepeated`) y los rechazados (`ReviewRefused`). Se consulta en `GET /api/admin/cloud-audit`. Cada rechazo del centro escribe además una línea con código, ruta e identificador de seguimiento, el mismo que recibe quien llamó.

La aplicación solo puede añadir filas al historial. **No es inmutable**: quien tenga `pos_owner` o el control del servidor puede alterarlo.

## Pruebas

`ReconciliationTests`, `FinancialReconciliationTests` y `FinancialAcceptanceTests`, contra PostgreSQL y Supabase reales. La última usa procesos separados, tres sucursales, un corte de red, un reinicio y una baja a mitad de turno. [Tabla de esperado y obtenido](audits/sprint-02.1.md#prueba-financiera-integral).
