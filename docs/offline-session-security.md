# Tiempo y sesión sin conexión

Cómo mide la caja las 24 horas de trabajo sin internet, y qué no puede garantizar. Amplía [ADR 003](cloud-identity.md).

## Política

- Entrar, cambiar de cuenta y administrar usuarios exige conexión.
- Una sesión validada opera como máximo 24 horas desde la última validación correcta. Caduca aunque la red siga caída.
- Una caída, un `429`, un `5xx` o un `401`/`403` sin la marca de la autoridad **no extienden ni revocan** la sesión.
- Una revocación confirmada por la autoridad la termina en el acto.
- El plazo se fija con la hora UTC del servidor y solo una respuesta suya puede renovarlo.

## Cómo se mide

La concesión llega con emisión y vencimiento del servidor. Se acepta solo si la hora de la caja difiere menos de dos minutos.

Desde entonces, la hora que decide es la mayor entre:

1. la del sistema, y
2. la última hora comprobada más el tiempo transcurrido según el contador monotónico, que no depende de la fecha.

Nunca retrocede. Se guarda en SQLite cifrada, en `clock_state`, como mucho una vez por minuto. Así sobrevive a reinicios, cortes de luz y restauraciones.

| Situación | Qué ocurre |
|---|---|
| Cambio de zona horaria u horario de verano | Nada: todo se mide en UTC |
| Corrección de hasta 5 minutos | Nada |
| Se atrasa la fecha con el programa abierto | El plazo sigue corriendo con el contador monotónico. No se gana tiempo. Queda `ClockWentBack` en la auditoría |
| Se apaga, se atrasa la fecha y se enciende | La sesión no se puede usar: `clock_skew`. Se recupera al corregir la hora o al validar con la autoridad. Los pendientes siguen intactos |
| Se adelanta la fecha | La concesión puede vencer antes. Nunca después |
| Se adelantó por error y se corrige | La caja recuerda la hora adelantada. Lo deshace la siguiente respuesta de la autoridad |
| Suspensión o hibernación | En Windows el contador las incluye. En macOS no, y manda la hora del sistema al despertar |
| Restauración de un respaldo | Las sesiones no se copian. Hay que entrar en línea |
| Vuelve la red | La validación confirma la hora y aplica bajas y cambios de rol |
| Falla la sincronización | No afecta al plazo |

Mientras la hora no es fiable solo se admite `POST /api/auth/revalidate`, que pregunta a la autoridad.

El contador en Windows es `QueryPerformanceCounter`, que [según Microsoft](https://learn.microsoft.com/en-us/windows/win32/sysinfo/acquiring-high-resolution-time-stamps) incluye suspensión e hibernación. No se comprobó en un equipo físico.

## Lo que no garantiza

**No es una protección absoluta.** El programa corre en la PC del negocio, y quien administra Windows controla la fecha, el disco y los procesos.

- **Tiempo apagado.** Nadie lo mide sin conexión. Si se atrasa la fecha a un momento posterior a la última hora guardada, ese tramo no se cuenta. Un administrador de la PC puede repetirlo.
- **Disco restaurado por completo.** Devolver toda la carpeta a un estado anterior devuelve también la hora guardada.
- **Programa o memoria alterados.** Fuera del alcance de cualquier control local.
- **Hasta un minuto.** Es lo que puede perder un corte de luz.

El daño posible es acotado: alguien ya autenticado seguiría vendiendo sin conexión en esa caja. No obtiene otro rol ni administra usuarios. Y al volver la red, el centro comprueba el permiso **actual**: las ventas de una persona dada de baja quedan en [conciliación](financial-reconciliation.md), nunca aceptadas en silencio.

Para reducirlo: que los cajeros usen cuentas estándar de Windows, sin permiso para cambiar la hora, y sincronización de hora activa.

## Pruebas

`OfflineClockTests`, 12 casos: un segundo antes y justo a las 24 horas, reinicios, saltos en ambos sentidos, suspensión, zona horaria, baja confirmada y restauración. Usan un reloj simulado; no se cambia la hora del equipo ni se espera un día.
