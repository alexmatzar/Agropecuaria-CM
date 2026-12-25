# Rendimiento de la sincronización

Mediciones del 24 de diciembre de 2026 con datos ficticios. **Medido** y **proyectado** se distinguen siempre. Todo ocurre en una sola Mac: demuestra el comportamiento del programa, no la latencia de internet ni la capacidad de una nube.

## Antes y después

| | Antes | Ahora | Origen |
|---|---|---|---|
| Solicitudes en reposo | 2 cada 2,5 s | 1 cada 60–66 s | Código |
| Solicitudes en 180 s de reposo | 144 | **2** | Antes calculado, ahora medido |
| Por equipo y mes de 30 días | 2 073 600 | ≈ 43 200 de datos y hasta 2 880 de permisos | Proyección |
| Reducción | | **≈ 97,8 %** | Proyección. Objetivo: más de 95 % |
| Envío de una venta | En el siguiente ciclo | Al confirmar | Medido abajo |
| Renovación de identidad | Cada minuto | Cerca del vencimiento, una por hora | Código y pruebas |
| Página HTML o 403 de un proxy | Suspendía las ventas | Se trata como caída | Prueba con procesos reales |

Las garantías no cambiaron: orden por dispositivo, acuse solo después de confirmar en PostgreSQL, evento e inbox en una transacción y entrega al menos una vez.

## Resultados medidos

| Medida | p50 | p95 | p99 | Máximo | Objetivo |
|---|---:|---:|---:|---:|---|
| Confirmación local, 1 000 ventas seguidas | 3,0 ms | **6,4 ms** | 156,0 ms | 173,8 ms | p95 < 250 ms |
| Confirmación local sin nube, 100 ventas | 4,7 ms | 5,9 ms | 6,6 ms | 160,0 ms | — |
| Desde la venta hasta el acuse central, 100 ventas espaciadas | 208 ms | **492 ms** | 655 ms | 659 ms | p95 < 5 s |

| Medida | Valor |
|---|---:|
| 1 000 ventas registradas por la API local | 6,0 s |
| Cola vacía después de la última | 20,2 s, unas 38 ventas por segundo |
| 100 ventas pendientes, desde que la autoridad vuelve | 4,4 s |
| Solicitudes para entregar 1 000 ventas | 1 006 |
| Subida y bajada HTTP por venta | 3 218 y 832 bytes |
| Tamaño medio del evento de venta | 2 865 bytes, máximo 3 137 |
| Crecimiento de SQLite cifrada por venta | 5 231 bytes |
| Reposo, 180 s | 2 solicitudes, 570 bytes de subida y 642 de bajada. Ninguna a Auth |

Al final se compararon la caja y la nube: 1 200 ventas, 1 200 identificadores distintos y Q34 800,00, el importe que corresponde a las líneas vendidas.

La cola larga de la confirmación local se analiza [más abajo](#las-pausas-de-150-ms).

## Conciliación y límites

Sprint 02.1, misma Mac y también en Debug. Repetición de la tabla anterior con el código nuevo, 1 000 ventas:

| Medida | Sprint 01 | Sprint 02.1 | Objetivo |
|---|---:|---:|---|
| Confirmación local, p50 / p95 / p99 | 3,0 / 6,4 / 156,0 ms | 3,1 / 8,3 / 155,3 ms | p95 < 250 ms |
| Confirmación local sin nube, p95 | 5,9 ms | 8,4 ms | — |
| Hasta el acuse central, p50 / p95 | 208 / 492 ms | 197 / 503 ms | p95 < 5 s |
| 100 pendientes, desde que la autoridad vuelve | 4,4 s | 4,6 s | — |
| Cola vacía tras 1 000 ventas seguidas | 20,2 s | 28,2 s | — |
| Solicitudes en 180 s de reposo | 2 | 2 | — |

La reducción proyectada de solicitudes en reposo sigue en ≈ 97,8 %, con un objetivo de más del 95 %.

Como la última cola tardó más, se compiló la versión anterior y se midió el mismo día en la misma máquina: 22,4 y 25,2 s, frente a 27,5–31,3 s en cuatro ejecuciones de la nueva. Por evento son 24–31 ms frente a 28–33 ms, contando las variantes ensayadas, con el mismo tiempo mediano de servidor, 15 ms. Las cifras se solapan y dependen de cuántas pausas de 150 ms caen en cada ejecución. Puede haber una pequeña pérdida; no se aisló.

Cola retenida por la baja del cajero, con `reconcile`:

| Medida | 100 ventas | 500 ventas |
|---|---:|---:|
| Venta sin conexión, p95 | 7,5–11,7 ms | 7,2 ms |
| Desde la conexión hasta tener todas en revisión | 5,4–6,1 s | 20,1 s |
| Primera página de la lista, 100 operaciones | 137–147 ms | 286 ms |
| Decisión sobre 100 operaciones, ya aplicadas | 1,4–1,5 s | 1,5–1,7 s cada una |
| Desde la primera decisión hasta la caja sin pendientes | 2,4–3,5 s | 15,5 s |
| Entrega con un límite de 10 mensajes por segundo | 19,4–20,8 s | 118,3 s |
| Respuestas `429` en esa entrega | 5 | 31 |

Con el límite estricto no se perdió ni repitió ninguna venta. Los límites normales, 50 por segundo, están activos en todas las demás mediciones y no produjeron ningún rechazo.

### Las pausas de 150 ms

Los máximos se agrupan alrededor de 155 y 305 ms, tanto en la versión anterior como en la nueva. Aparecen al vender y enviar a la vez, y son múltiplos de 150 ms: la hipótesis es una espera fija del proveedor de SQLite al encontrar la base ocupada. **No está confirmada.** Las mediciones descartan el respaldo automático. Activar `busy_timeout` y simplificar la escritura del acuse no las redujo, así que esos cambios no se conservaron. El p95 está muy por debajo del objetivo; queda como deuda.

## Método

```bash
bash scripts/supabase-local.sh --test start
bash scripts/supabase-local.sh --test measure 1000
bash scripts/supabase-local.sh --test reconcile 100
```

MacBook Pro con Apple M4, 10 núcleos y 16 GB; compilación Debug; Docker Desktop. Cloud.Api y LocalApi son los procesos reales, con SQLite cifrada y Supabase local. [demo.mjs](../tools/supabase/demo.mjs) crea un negocio, registra ventas de una a tres líneas por HTTP y cronometra desde la solicitud hasta la respuesta. Un contador entre la caja y los servicios suma solicitudes y bytes en texto claro: no incluye TLS ni TCP. El acuse se observa consultando `/api/sync/status`, lo que añade unos milisegundos. Para la recuperación se mata Cloud.Api, se venden 100 y se vuelve a iniciar. Una ejecución dura unos cinco minutos, tres de ellos de reposo.

La tabla muestra la segunda de dos ejecuciones, hecha sobre el código posterior a la auditoría. La primera dio resultados parecidos: p95 de 5,4 ms en la confirmación local y 545 ms hasta el acuse, 21,6 s para vaciar la cola, y las mismas dos solicitudes en reposo. La bajada por venta varió más, de 501 a 832 bytes, porque depende de cuántas ventas propias devuelve la descarga. Dos ejecuciones en un equipo de desarrollo no bastan para dimensionar.

## Lo que no está medido

- Latencia, pérdida y ancho de banda de una conexión real, y el costo de TLS.
- Varias sucursales a la vez y reconexión simultánea de muchos equipos.
- Windows, discos mecánicos y antivirus.
- El aviso del sistema operativo al recuperar la red. Está implementado; las pruebas cubren la lógica con una señal simulada y el reintento por tiempo con procesos reales.
- Días completos de reposo. La cifra mensual es una proyección.

El tamaño por venta en PostgreSQL se mide aparte en el [presupuesto](cloud-budget.md#medición-reproducible-sobre-el-código-del-pos).
