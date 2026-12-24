# Sprint 01 — registro de trabajo y auditoría

Rama `v2`, 24 de diciembre de 2026. Punto de partida `151fd68`. Todo se verificó en una Mac con datos ficticios; no se publicó, desplegó ni contrató nada.

## Fases

| Fase | Resultado | Commit |
|---|---|---|
| 1. Auditoría inicial | Línea base: 128 pruebas generales, 24 de integración, 3 omitidas por requerir Windows | — |
| 2. Supabase local | Cinco servicios fijados por digest, solo en loopback | `cfc82f1` |
| 3. PostgreSQL y aislamiento | Migración 009, RLS, `pos_owner` y `pos_app` | `40223d6` |
| 4 y 5. Identidad y sincronización | Login, MFA, recuperación, revocación, sondeo adaptativo | `38d609f`, `df89278` |
| 6 y 7. Fotos y retiro de Firebase | Storage privado, CI, scripts y documentación | `7291177` |
| 8. Auditoría y correcciones | Esta página | `d69958c` |

## Decisiones

- **SQLite permanece en la versión 9.** La columna `operators.firebase_uid` guarda el principal interno. Renombrarla obligaba a cambiar de esquema, y el servicio Windows rechaza otro esquema al actualizar.
- **Compose propio en lugar de la CLI de Supabase.** La CLI publica sus puertos en todas las interfaces.
- **La migración corre aparte del servidor.** Cloud.Api solo comprueba que el esquema esté completo y nunca recibe `pos_owner`.
- **RLS activa, no forzada para el dueño.** `pos_owner` debe crear el primer negocio y vincular identidades. No atiende solicitudes.
- **La revocación viaja en la descarga ordinaria.** Evita una consulta de permisos por minuto.
- **`tools/firebase/node_modules` y `.data/firebase-auth` siguen en el disco de esta Mac.** Git los ignora y ningún proceso los usa. Se pueden borrar cuando su dueño lo decida.

## Auditoría final

Cuatro revisores independientes (seguridad, integridad y sincronización, operación, y sobreingeniería con criterio Ponytail) leyeron la diferencia completa `151fd68..7291177` sin participar en su construcción. Otros cuatro intentaron refutar cada hallazgo leyendo el código. Se confirmaron 32 notas, tres de ellas repetidas entre revisores. Ninguna crítica y una alta.

Las correcciones del servidor y del servicio local tienen prueba automática; se comprobó, retirándolas en una copia aparte, que esas pruebas fallan sin ellas. Las de guiones y registros del contenedor se comprobaron a mano y no tienen prueba.

| Severidad | Hallazgo | Estado | Corrección |
|---|---|---|---|
| ALTA | Un reloj local desviado más de dos minutos cerraba una sesión válida y lo presentaba como cuenta revocada. Regla anterior al sprint | Corregido | Código `clock_skew`. No concede, extiende ni cierra; aplica los cambios de rol |
| MEDIA | Tras una venta rechazada por la nube no había descarga, y una baja del cajero podía tardar 15 minutos en verse | Corregido | El rechazo despierta la revisión de la sesión |
| MEDIA | Cerrar sesión esperaba a que terminara una renovación en curso | Corregido | La sesión local termina primero; el aviso al proveedor va después |
| MEDIA | `reset-mfa` no degradaba una sesión administrativa ya abierta | Corregido | Cloud.Api exige que el factor siga existiendo en cada solicitud |
| MEDIA | El único administrador sin su aplicación TOTP no tenía salida | Corregido | `--reset-admin-mfa`, solo con `pos_owner` y auditado |
| BAJA | Se aceptaban contraseñas de 128 caracteres; el proveedor lee 72 bytes. Un restablecimiento podía quedar a medias | Corregido | Una regla compartida, comprobada antes de cambiar nada |
| BAJA | El límite de correos de recuperación delataba qué direcciones tienen cuenta | Corregido en la API local | Misma respuesta 202. Persiste al llamar directo a Supabase Auth |
| BAJA | Un fallo al cerrar la sesión temporal ocultaba una recuperación correcta | Corregido | Cierre de mejor esfuerzo |
| BAJA | Una respuesta con codificación inválida se propagaba como error no controlado | Corregido | Se trata como caída, o como rechazo sin acuse |
| BAJA | El log del contenedor PostgreSQL guardaba las contraseñas locales aleatorias | Corregido | `log_statement=none`. Revisado con un entorno nuevo: cero coincidencias |
| BAJA | Los guiones no permitían una segunda instalación en la misma Mac | Corregido | Respetan `AGROPECUARIA_WORKSPACE`. Recorrido completo ensayado |
| BAJA | `init` podía crear secretos nuevos con volúmenes existentes | Corregido | La misma guarda que `start` |
| BAJA | Una indicación de comando mal escrita y tres documentos desactualizados | Corregido | — |
| BAJA | Faltaban pruebas de acuse ajeno, cuenta compartida, bloqueo de Production, rechazos de fotos y cursor adelantado | Corregido | Añadidas |
| INFORMATIVA | Límites por IP sin efecto en local, fin de línea de las migraciones, credenciales sobrantes en la semilla, ruta `/status` sin uso | Corregido | — |
| INFORMATIVA | Código repetido entre `CloudReplication` y `CloudDirectory`; tres interfaces de autoridad que podrían ser una; ajustes sin uso (`LocalApi.AccessToken`, `Identity.Mode` del instalador) | Aceptado | Deuda. No cambia el comportamiento |

### Segunda lectura de las correcciones

Dos revisores nuevos leyeron solo las correcciones. No encontraron fallos críticos ni altos. Sus ocho observaciones se corrigieron:

| Severidad | Observación | Corrección |
|---|---|---|
| MEDIA | Una prueba de recuperación dependía de completar cinco pasos en un segundo | El entorno local usa 60 segundos entre correos a una misma cuenta |
| MEDIA | La guía del servicio Windows llevaba a duplicar secciones de `service.json`, lo que impide arrancar | Indica qué sección es nueva y cuáles se reemplazan |
| BAJA | Una página con estado 200 en lugar de JSON se tomaba como contraseña cambiada o cuenta creada | Se trata como caída del proveedor |
| BAJA | El retiro del segundo factor se auditaba antes de completarse | Se registran solicitud y resultado, también en la ruta HTTP |
| BAJA | `reset-admin-mfa` creaba una instalación nueva si la carpeta estaba mal escrita | Se detiene e indica la ruta |
| BAJA | `AGENTS.md` no mencionaba el nuevo uso de `pos_owner` | Actualizado |
| BAJA | Esta página atribuía pruebas a correcciones que no las tienen | Precisado, y añadida la prueba de `HttpCloudAuthority` |
| INFORMATIVA | La guía local dejaba una variable apuntando a la semilla | Indica usar una terminal nueva |

## Pruebas al cierre

| Comando | Resultado |
|---|---|
| `bash scripts/check.sh` | 151 superadas, 0 fallidas, 3 omitidas por requerir Windows. La solución WPF compila sin advertencias |
| `bash scripts/supabase-local.sh test` | 75 superadas, 0 fallidas, en dos ejecuciones seguidas |
| `node --test scripts/check-cloud-costs.mjs` | 5 superadas |
| `bash scripts/supabase-local.sh --test measure 1000` | [Resultados](../sync-performance.md) |

## Riesgos residuales

1. **Sin validar fuera de esta Mac.** Supabase alojado, TLS, SMTP real, servicio Windows, MSI y GitHub Actions no se ejecutaron en este sprint.
2. **Respaldo central sin ensayar.** PostgreSQL, cuentas de Auth y fotos son tres partes distintas. Falta un simulacro de recuperación.
3. **Primer registro del segundo factor.** Confía en quien conozca la contraseña temporal.
4. **Un cajero dado de baja con ventas sin enviar detiene la cola** de ese equipo hasta que un administrador la concilie. No se pierde nada, pero no hay pantalla para resolverlo.
5. **Sin conexión**, un equipo no conoce las bajas durante un máximo de 24 horas, y atrasar su reloj alarga ese plazo.
6. **Cloud.Api no limita peticiones por sí misma**, salvo las transferencias simultáneas de fotos. Hace falta antes de exponerla.
7. **El entorno .NET 10.0.15 instalado en esta Mac tiene un aviso de seguridad publicado** (CVE-2026-128145). Actualizar a 10.0.16 o posterior, y compilar con esa versión lo que se distribuya.
8. **Invitar a una persona que ya tiene cuenta en otro negocio no está implementado.** El alta se rechaza.
