# Descuentos, anulaciones y devoluciones

Los importes están en centavos de GTQ. Los porcentajes usan puntos básicos enteros. Un punto básico equivale a 0,01 %. Por ejemplo, 500 representa 5 % y 725 representa 7,25 %.

## Permisos por sucursal

| Operación | Cajero | Administrador |
|---|---|---|
| Cotizar y cobrar | Hasta su límite individual | Sin el límite de cajero |
| Fijar el límite de otro usuario | Sin acceso | Solo para cajeros activos, con conexión |
| Consultar el detalle de ajustes, anular y devolver | Sin acceso | Con sesión vigente |

El rol Viewer carece de estos permisos. El turno debe estar abierto y las ventas solo las cobra su titular. Cada cajero comienza con límite cero. Desactivar al cajero o cambiarle de rol elimina su límite. Cualquier administrador activo de la sucursal puede gestionarlo. Se conserva la protección del último administrador.

1. Consultar `GET /api/admin/users`. Leer el identificador y la versión del cajero activo.
2. Enviar `PATCH /api/admin/users/{id}` con el rol y estado del cajero, el nuevo límite y la versión leída. Para revocar, enviar cero. El siguiente ejemplo concede hasta 7,25 % a un cajero cuya versión actual es 3.

```json
{ "role": "Cashier", "isActive": true, "maxDiscountBasisPoints": 725, "expectedVersion": 3 }
```

Si dos administradores operan sobre la misma versión, el segundo recibe 409 y debe consultar los valores actuales. La auditoría central conserva el administrador, el usuario afectado, el límite previo y el nuevo. El campo opcional admite de 0 a 10000. Un cambio de límite requiere versión. Omitir el campo conserva el límite de un cajero que sigue activo.

La autoridad de cuentas entrega el permiso al iniciar sesión o revalidarla. `GET /api/auth/me` devuelve el valor vigente localmente. Una terminal sin conexión usa la última concesión válida hasta su vencimiento, como máximo 24 horas. La administración de permisos y el cambio de cuenta requieren conexión. Un recorte remoto no llega a una terminal desconectada de inmediato. Si la venta pendiente ya supera el permiso central, el servidor la deja pendiente de conciliación y el estado indica `AttentionRequired`. Revisar el historial y resolver el conflicto antes de continuar la sincronización ordenada. No borrar la cola ni volver a cobrar.

## Cotización y venta

`POST /api/sales/quote` recibe las líneas y, de forma opcional, el descuento. La consulta calcula el precio sin reservar existencias ni registrar el cobro.

```json
{
  "lines": [
    { "productId": "29405494-15e2-4769-9a06-532b0f365f9c", "unit": "Pound", "quantity": 18 }
  ],
  "discount": {
    "reason": "Oferta de temporada",
    "lines": [{ "lineNumber": 1, "value": { "amountMinor": 300 } }],
    "order": { "basisPoints": 250 }
  }
}
```

A Q5 por libra, el precio bruto es Q90. Primero se descuentan Q3 de la línea. Después se aplica 2,5 % sobre Q87, que redondea a Q2,18. El cliente paga Q84,82. El descuento combinado de Q5,18 supera el límite de un cajero con 5 %.

- Las líneas se numeran desde 1, en el orden del recibo. Cada descuento usa un monto fijo o un porcentaje. El motivo debe tener de 4 a 200 caracteres. Se rechazan líneas repetidas y descuentos que dejan una línea en cero. Los administradores también respetan esta regla. El MVP no registra obsequios.
- El descuento global se distribuye proporcionalmente sobre los importes pendientes después de los descuentos individuales. Los centavos restantes se asignan por mayor residuo, con desempate por orden de línea. El límite se aplica a cada línea sobre su bruto, incluyendo su parte del descuento general. Un redondeo que supere el límite se rechaza.
- Para confirmar, enviar los mismos datos a `POST /api/sales` junto con `operationId`, `shiftId` y `payment` según [el contrato de caja](cash.md). El servidor vuelve a consultar precios, comprobar permisos y descontar existencias bajo transacción. La cotización por sí sola no autoriza una venta.

## Anular o devolver

Consultar `GET /api/admin/sales/{saleId}` para ver el detalle original, los ajustes y el saldo reembolsable por medio. Solo se admiten recibos con pago verificable. Los recibos históricos sin turno permanecen como historial.

- **Anulación**. Usar `POST /api/admin/sales/{saleId}/void` para una venta equivocada sin devoluciones previas cuyo turno sigue abierto. Enviar la operación, el turno, la revisión vigente, el motivo y el reintegro completo. Omitir `lines`. La anulación devuelve al inventario todos los productos.
- **Devolución**. Puede realizarse en un turno posterior. Primero consultar `POST /api/admin/sales/{saleId}/returns/quote` con el arreglo de artículos que se devuelven. La respuesta desglosa el reembolso y muestra lo disponible en cada medio. Confirmar mediante `POST /api/admin/sales/{saleId}/returns` con los datos del ajuste y esas mismas líneas. Para una devolución total incluir todas las cantidades pendientes.

Ejemplo para devolver una libra de una venta con precio neto de Q4,50 por libra, pagada en efectivo.

```json
{
  "operationId": "a3a58ac2-83c9-4cdf-8daf-f6df2a3258c9",
  "shiftId": "ad432aa3-6e6a-4874-9fdc-1311f67da50b",
  "expectedRevision": 2,
  "reason": "Excedente devuelto en buen estado",
  "refund": { "cashMinor": 450 },
  "lines": [{ "lineNumber": 1, "unit": "Ounce", "quantity": 16, "restock": true }]
}
```

El campo `restock` es obligatorio. Usar `false` para material dañado o no vendible. La cantidad queda registrada como devuelta sin incrementar las existencias. Para cada línea se calcula cuánto corresponde a toda la cantidad devuelta hasta ese momento y se resta lo ya reintegrado. Por ejemplo, Q14 entre tres devoluciones iguales produce Q4,67, Q4,66 y Q4,67. Agrupar fracciones si no alcanzan un centavo o dejarían un saldo sin importe.

El efectivo solo se descuenta del turno en curso y no puede exceder su saldo. Cada medio queda limitado a lo cobrado originalmente menos lo ya devuelto. Para tarjeta y transferencia registrar `cardMinor` o `transferMinor` con un folio externo nuevo en `cardReference` o `transferReference`. Confirmar primero el reintegro por el medio externo. El POS solo lo registra. No repetir un reintegro externo por una respuesta perdida. No introducir datos bancarios en folios o motivos.

## Integridad y actualización

Cada ajuste conserva la venta, el operador, el titular del turno, el motivo y la revisión de caja. Si se pierde la respuesta, repetir el mismo cuerpo e identificador en la misma ruta. Un conflicto de revisión exige revisar caja antes de confirmar una operación nueva. El movimiento de caja, las existencias, la auditoría, el resultado y la cola se confirman juntos. La nube y las réplicas recalculan cantidades, pagos y descuentos antes de avanzar su cursor.

Respaldar y revisar pendientes antes de actualizar. Aplicar primero las migraciones PostgreSQL hasta 008 y actualizar todos los servicios a SQLite v9 antes de usar estas funciones. Se mantienen las ventas pagadas de v6. Los clientes anteriores carecen de los contratos de devolución y descuentos. La integración bancaria, documentos fiscales y pantallas WPF quedan fuera de esta entrega.
