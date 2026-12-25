# Sprint 02.1 — integridad financiera, conciliación y seguridad operacional

Rama `v2`, 24 de diciembre de 2026. Punto de partida `cfa9eb8`. Continúa la [auditoría del Sprint 01.2](sprint-01.2.md). Todo se probó en local y en CI, con datos ficticios. No se desplegó ni contrató nada, y Production sigue bloqueado.

## Resultado por objetivo

| Objetivo | Estado | Documento |
|---|---|---|
| A. Conciliar pendientes rechazadas | Completado. Falta la pantalla | [ADR 006](../adr-006-financial-reconciliation.md), [guía](../financial-reconciliation.md) |
| B. Inventario, pagos y caja | Completado | [Prueba integral](#prueba-financiera-integral) |
| C. Idempotencia, concurrencia y recuperación | Completado | [Fallos y recuperación](../financial-reconciliation.md#fallos-y-recuperación) |
| D. Tiempo sin conexión | Completado, con [límites](../offline-session-security.md#lo-que-no-garantiza) | [Tiempo y sesión](../offline-session-security.md) |
| E. Límites de solicitudes | Completado para un proceso | [Límites](../rate-limiting.md) |
| F. Activación y recuperación de administradores | Completado en las API. Falta el campo en WPF | [Segundo factor](../cloud-identity.md#segundo-factor-y-recuperación) |
| G. Auditoría e indicadores | Completado, sin envío a un sistema externo | [Auditoría](../financial-reconciliation.md#auditoría) |

## El problema, antes y después

Un cajero vende sin conexión, se le da de baja y la caja vuelve a conectarse.

| | Antes | Ahora |
|---|---|---|
| Ventas en el centro | Ninguna | Todas conservadas, fuera de los libros |
| Rastro central | Ninguno | Original, causa, autor, equipo e historial |
| Salida | Ninguna sin tocar datos | Decisión de un administrador, con motivo |
| Ventas nuevas en la caja | Seguían | Siguen |

## Prueba financiera integral

`FinancialAcceptanceTests`: dos negocios, tres sucursales y cajas en procesos separados, contra PostgreSQL y Auth reales. La sucursal principal pierde la conexión y vende 120 veces, con efectivo, cambio, pagos mixtos de tarjeta y transferencia, y descuentos. Mientras tanto se da de baja al cajero y la caja se reinicia. Al volver la red, dos administradores deciden a la vez, el centro se reinicia, una respuesta se pierde, una venta se cuestiona y se compensa con una devolución real. Las otras dos sucursales siguen trabajando sin esperar.

El caso obligatorio de 50 ventas sin conexión, un descuento, una devolución parcial y el cierre del turno tiene su propia prueba, `AShiftWithFiftyOfflineSalesADiscountAReturnAndItsCloseIsRegularizedInOrder`.

Las 72 comprobaciones dieron **obtenido igual a esperado**. Los valores esperados se calculan aparte, a partir de lo que la prueba vendió. Importes en centavos.

| Comprobación | Negocio A, sucursal 1 | Negocio A, sucursal 2 | Negocio B |
|---|---:|---:|---:|
| Ventas registradas y distintas | 131 | 12 | 12 |
| Total vendido | 181 450 | 16 500 | 16 500 |
| Descuentos | 800 | 0 | 0 |
| Efectivo neto cobrado | 156 650 | 14 100 | 14 100 |
| Cambio entregado | 73 550 | 6 900 | 6 900 |
| Tarjeta | 15 500 | 1 500 | 1 500 |
| Transferencia | 9 300 | 900 | 900 |
| Reintegros en efectivo | 2 000 | 0 | 0 |
| Reintegros en tarjeta | 500 | 0 | 0 |
| Efectivo esperado en turnos | 189 650 | 34 100 | 34 100 |
| Diferencia de arqueos | 0 | 0 | 0 |
| Maíz, saldo y suma de movimientos (microlibras) | 2 015 500 000 | 2 274 500 000 | 2 274 500 000 |
| Comederos | 220 | 247 | 247 |
| Existencias de la caja iguales al centro | Sí | Sí | Sí |
| Eventos centrales y último cursor | 142 | 17 | 17 |
| Identificadores repetidos | 0 | 0 | 0 |
| Pendientes en la caja | 0 | 0 | 0 |
| Conciliaciones abiertas | 0 | 0 | 0 |
| Operaciones conciliadas | 120 | 0 | 0 |
| Decisiones con autor y motivo | 121 | 0 | 0 |

## Pruebas

| Grupo | Superadas | Fallidas | Omitidas |
|---|---:|---:|---:|
| Generales, sin servicios | 163 | 0 | 3, exclusivas de Windows |
| Integración con Supabase y procesos reales | 101 | 0 | 0 |
| Modelo de costos | 5 | 0 | 0 |

Los reinicios, caídas y respuestas perdidas se provocan sobre procesos reales. El reloj sin conexión usa un tiempo simulado: no se cambió la hora del equipo.

Pruebas anteriores que hubo que tocar, sin rebajar lo que exigen:

- La de aislamiento crea sus tablas de referencia con el esquema anterior a la 009, para seguir probando esa migración.
- La que cuenta migraciones espera 11.
- El alta de administradores de los auxiliares hace el paso del correo, y comprueba que sin él se rechaza.
- La captura de registros guardaba 200 líneas por proceso; ahora guarda el registro entero, así que la búsqueda de secretos lo cubre todo.

### CI de Windows

El ensayo del MSI falló dos veces y las dos quedan a la vista:

1. `b7ea72d`: defecto de este sprint, la hora guardada dentro de la huella. Corregido en `8f10cde`.
2. `8f10cde`, primer intento: el arranque sin entorno de la tabla siguiente. El segundo intento, sin cambios, pasó.

### Compatibilidad

Se compiló la versión `cfa9eb8` y se ejecutó contra el servidor nuevo:

| Caso | Resultado |
|---|---|
| PostgreSQL 009 → 011 con 2 400 ventas de la versión anterior | Migrado, mismas ventas |
| Caja anterior con servidor nuevo y cajero dado de baja | Conserva las 5 pendientes, informa `sync_rejected` y libera de una en una |
| Base SQLite v9 creada por ese programa, con 4 pendientes, abierta por el nuevo | Actualizada a v10; las 4 terminan en los libros |
| Programa anterior sobre la base v10 | Se niega a abrirla, sin tocarla |
| Administrador nuevo en una caja anterior | No puede entrar hasta confirmar su correo desde una actualizada. La caja anterior lo muestra como centro no disponible |

## Segunda pasada

La hizo **quien desarrolló el sprint**, sin agentes ni otras personas. No es una revisión independiente.

| Severidad | Hallazgo | Estado |
|---|---|---|
| ALTA | La caja leía dos veces el cuerpo del rechazo: solo la primera venta retenida llegaba al centro | Corregido. Lo encontró la prueba con procesos |
| ALTA | Si el proveedor permitiera cambiar el correo sin confirmar el anterior, quien tuviera la contraseña temporal podría recibir el código y activarse como administrador | Corregido: solo vale el correo registrado en el centro. La prueba falla si se quita la protección |
| ALTA | El actualizador de Windows compara una huella de toda la base. La hora guardada cada minuto la cambiaba, y una actualización correcta podía darse por fallida | Corregido. Lo encontró el ensayo del MSI en CI |
| MEDIA | Una decisión sobre 500 operaciones tardaba más que los 10 s que espera la caja | Corregido: 100 por decisión, 1,5 s |
| MEDIA | Las solicitudes en espera de un negocio ocupaban lugares de todos | Corregido: el turno del negocio va antes que el común |
| MEDIA | Las decisiones repetidas o rechazadas no dejaban rastro | Corregido |
| MEDIA | En el ensayo del MSI, tras instalar a propósito un paquete incorrecto, el servicio arrancó una vez sin su entorno `Staging` y se negó a funcionar. El mismo código pasó al repetirlo | **Abierto.** Intermitente, sin causa confirmada. Este sprint no tocó el instalador |
| BAJA | La espera entre reintentos crecía aunque la cola avanzara | Corregido |
| BAJA | Pausas de unos 150 ms al vender y sincronizar a la vez. Ya existían | [Medido](../sync-performance.md#las-pausas-de-150-ms), sin corregir |
| BAJA | Quien conozca la contraseña temporal puede registrar su propia aplicación e impedir la entrada a la persona legítima, sin obtener acceso | Documentado. Otro administrador lo resuelve |
| BAJA | Una operación bloqueada por no cuadrar no tiene procedimiento de intervención | Documentado, en la [hoja de ruta](../roadmap.md#deuda-técnica-registrada) |
| INFORMATIVA | `cloud_reviews` y su historial no se podan | Documentado |
| INFORMATIVA | Los límites se multiplican con varias réplicas | Documentado |
| INFORMATIVA | Quien administre la base central puede alterar la auditoría | Documentado |

No quedan hallazgos críticos ni altos conocidos dentro del alcance.

## Riesgos que siguen abiertos

- Un administrador de la PC puede ganar tiempo sin conexión apagándola y atrasando la fecha. El centro comprueba los permisos al volver.
- El proveedor de identidad recibe directamente los intentos de entrada; Cloud.Api no los limita.
- Una instalación de Windows con la base v9 necesita el procedimiento de migración separado: el servicio solo abre su propio esquema.
- El arranque intermitente del servicio de Windows durante una actualización fallida. La hipótesis es que Windows lo inicia antes de que el instalador termine de escribir su entorno. Conviene resolverlo antes de instalar en la tienda.
- Nada de esto se probó en Windows físico, con una red real ni en una nube desplegada.

## Costos

0 USD de infraestructura: Docker local, repositorio público y ejecutores estándar de GitHub. No se usaron subagentes, flujos con agentes ni API externas de IA. El consumo de la suscripción de Claude no se puede comprobar desde el repositorio.
