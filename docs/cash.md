# Caja por cajero en el backend

Ver también [descuentos, anulaciones y devoluciones](sale-adjustments.md). Los ajustes se registran como nuevos movimientos. `salesMinor` conserva las ventas cobradas después de descuentos y antes de reembolsos. Para el neto del turno, restar `refundedCashMinor`, `refundedCardMinor` y `refundedTransferMinor`. Solo el primero reduce el efectivo esperado. El acumulado `discountMinor` muestra los descuentos concedidos al vender.

El MVP tiene un cajón de efectivo por sucursal y un turno abierto a la vez. La sesión identifica a quien opera. El turno sobrevive a reinicios, cambios de cuenta y cortes de red. Cerrar sesión deja el turno abierto. Un relevo normal requiere contar, cerrar e iniciar un turno nuevo con el fondo físico recibido.

Todos los importes están en **centavos enteros de GTQ**. El servicio calcula los precios y el vuelto. Conserva el movimiento original y la situación de la caja después de cada operación. No hay edición, borrado ni reapertura de un cierre.

## Permisos

| Acción | Cajero | Administrador |
|---|---|---|
| Abrir con fondo inicial mayor o igual a cero | Sí | Sí |
| Cobrar y hacer arqueos intermedios | Solo turno propio | Solo turno propio |
| Consultar turnos y movimientos | Solo los propios | Toda la sucursal |
| Registrar entrada o retiro de efectivo | Sin acceso | Con motivo obligatorio |
| Cerrar | Solo turno propio | Propio o de otro cajero con motivo obligatorio |

Viewer carece de acceso a las rutas de caja. El historial general de ventas muestra turno y vuelto solo al titular y al administrador. Los folios externos están en el diario restringido. En cada escritura se comprueban sesión vigente, permiso, autoridad de escritura y estado de restauración dentro de la misma transacción SQLite que modifica el negocio. Se conserva el identificador del titular y el del operador efectivo, además de su rol en ese momento.

## Flujo de la API local

Se requiere el token local de sesión. Cada acción nueva lleva su propio UUID en `operationId`. Al perder la respuesta, repetir el mismo cuerpo con el mismo usuario y rol. Esto permite recuperar el recibo original incluso después de cerrar. Un identificador reutilizado con contenido, acción o identidad diferente genera un conflicto. Antes de continuar tras un reintento, consultar el turno actual.

1. `POST /api/cash/open` requiere `operationId` y `openingMinor`. El turno toma el mismo UUID de la apertura y comienza en revisión 1.
2. `POST /api/sales` requiere un turno y un pago. Se guarda la venta completa o se revierte todo, incluido inventario, pago, auditoría, resultado y evento de sincronización. Cada venta aumenta la revisión. Una caja sin abrir o un turno anterior impiden cobrar.
3. `GET /api/cash/shifts` devuelve `occupied` y hasta 100 turnos visibles, del más reciente al más antiguo. Un turno abierto tiene `closedAtUtc` nulo. Si otro cajero tiene el turno, solo se indica que la caja está ocupada. `GET /api/cash/shifts/{id}/entries?afterRevision=0` entrega hasta 100 movimientos en orden. Para seguir, usar la última `shift.revision` recibida.
4. Los arqueos, cierres y movimientos administrativos llevan `expectedRevision`. Si la caja cambió mientras se contaba, el servidor devuelve 409. Actualizar el diario y contar otra vez antes de confirmar. No reenviar automáticamente el mismo conteo con una revisión nueva.

### Venta mixta

Con el producto del [ejemplo del README](../README.md#unidades-y-venta) y un fondo de Q50, esta venta de Q90 recibe Q100 en efectivo, Q20 de tarjeta y Q10 por transferencia.

```json
{
  "operationId": "6eaba935-f42d-46aa-883e-d2b90d58004f",
  "shiftId": "ad432aa3-6e6a-4874-9fdc-1311f67da50b",
  "lines": [{ "productId": "29405494-15e2-4769-9a06-532b0f365f9c", "unit": "Pound", "quantity": 18 }],
  "payment": {
    "cashTenderedMinor": 10000,
    "cardMinor": 2000, "cardReference": "C-138",
    "transferMinor": 1000, "transferReference": "T-239"
  }
}
```

El cliente recibe Q40 de vuelto. Entran Q60 netos al cajón y quedan Q110 esperados. El saldo de efectivo se calcula con fondo inicial más efectivo neto y depósitos, menos retiros. Tarjeta y transferencia se acumulan por separado. El total de ventas debe ser positivo. Se rechazan importes negativos, pagos insuficientes, exceso electrónico y efectivo adicional en una venta cubierta íntegramente por medios electrónicos.

**Solo registrar pagos electrónicos confirmados por un medio externo.** El POS no procesa tarjetas, verifica abonos bancarios ni autoriza cargos offline. Un reintento local no debe iniciar otro cargo externo. Usar un folio único por medio y sucursal de 4 a 12 caracteres, con mayúsculas ASCII, al menos un número y guiones opcionales. Omitir el folio si el importe del medio es cero. Nunca escribir datos de tarjeta, cuentas, contraseñas o códigos de seguridad en folios o motivos.

### Arqueos, movimientos y cierre

`POST /api/cash/count` registra el conteo físico total y conserva el saldo esperado. El cajero puede ver el saldo. El MVP no hace conteo ciego ni desglose de billetes. Si hay diferencia, indicar un motivo de 4 a 200 caracteres.

```json
{ "operationId": "744a9986-d169-41e2-a4a5-881cde1c3eb3", "shiftId": "ad432aa3-6e6a-4874-9fdc-1311f67da50b", "expectedRevision": 2, "countedMinor": 11000 }
```

`POST /api/cash/movements` permite al administrador registrar una entrada (`Deposit`) o retiro (`Withdrawal`) por un importe positivo. El retiro no puede superar el saldo esperado. Estos movimientos no alteran el total de ventas.

```json
{ "operationId": "8670451d-aac8-4f50-8c5d-2db2b1a1748c", "shiftId": "ad432aa3-6e6a-4874-9fdc-1311f67da50b", "expectedRevision": 3, "direction": "Withdrawal", "amountMinor": 2000, "reason": "Depósito al banco" }
```

`POST /api/cash/close` exige un conteo final aun cuando el efectivo sea cero. Con Q90 esperados, el siguiente ejemplo deja una diferencia de −Q0.01. La diferencia se conserva como contado menos esperado. Un valor positivo indica sobrante. El turno siguiente requiere apertura explícita.

```json
{ "operationId": "68eca77e-365d-4b8e-a001-4b63311ec7cd", "shiftId": "ad432aa3-6e6a-4874-9fdc-1311f67da50b", "expectedRevision": 4, "countedMinor": 8999, "reason": "Falta un centavo" }
```

## Cortes, recuperación y despliegue

- Una sesión validada permite trabajar sin red hasta el vencimiento de su concesión, como máximo 24 horas. El inicio o cambio de cuenta requiere conexión. Si el turno queda sin titular conectado, el administrador podrá cerrar con conteo y motivo cuando tenga una sesión válida.
- El trabajador reintenta en orden al recuperar conexión. PostgreSQL comprueba la autoridad del equipo escritor y los permisos actuales del operador identificado por ese servicio. Recalcula pagos, vuelto, revisiones, saldos y diferencias antes de aceptar. La nube confía en el servicio local para identificar a la persona. Una credencial de equipo comprometida requiere revocación y revisión.
- Si el centro no puede aceptar una operación porque su autor perdió el permiso, la conserva con el resto de la cola y un administrador decide en la [conciliación](financial-reconciliation.md). Un cierre de turno espera a las ventas anteriores del mismo turno, así que el arqueo central no se calcula incompleto. Si los saldos no cuadran, queda bloqueada para intervención. Revisar `GET /api/sync/operations`. No borrar pendientes ni repetir la venta con otro identificador para forzar el envío. Los datos pendientes solo existen en el equipo hasta recibir acuse o respaldo.
- Una restauración desde la nube reconstruye los turnos a partir de los movimientos confirmados. Revalida los importes y el rol histórico sin generar cobros nuevos. Conciliar el dinero físico antes de reanudar la operación tras reemplazar un equipo.
- Actualizar primero Cloud.Api con la migración 005 y después la instalación local a SQLite v6. Antes de actualizar, respaldar y sincronizar cualquier instalación v5, especialmente si aún no se registró como escritora. Solo los escritores activos existentes durante la migración pueden enviar ventas antiguas `SaleCompleted` hasta la primera apertura. Las ventas históricas conservan turno y vuelto nulos. Las ventas nuevas usan `SalePaid`. Los clientes antiguos que omiten el pago requieren actualización.
- La prueba de integración usa [Supabase local](supabase-local.md). Para la versión actual aplicar las migraciones hasta 011 y actualizar a SQLite v10. Ver [recuperación de pendientes](disaster-recovery.md). Siguen pendientes la puesta en producción y el procesamiento bancario.
