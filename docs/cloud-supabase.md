# ADR 005 · Nube para la v2 con Supabase

**Decisión del 22 de diciembre de 2026.** El destino para identidad, PostgreSQL y objetos es Supabase. Esta decisión sustituye la selección de Firebase de [ADR 003](cloud-identity.md) y la de Google Cloud Storage. Conserva la autorización central, la sesión offline, el protocolo de [ADR 004](database-sync.md) y la caja local de [ADR 001](architecture.md). [Presupuesto y mediciones](cloud-budget.md) · [Calculadora sin conexión](cloud-costs.html).

**Alcance del piloto.** La versión de prueba incluye en su diseño caja, inventario, imágenes, gestión de usuarios, reportes e IA. Los permisos dependen de la función de la persona. No se introduce facturación recurrente, planes por negocio, licencias por nivel ni restricciones de acceso por pago. Las cifras de infraestructura sirven para planificar gastos internos. Ningún recurso queda autorizado para contratación o despliegue.

## Qué existe y qué cambia

| Componente | Estado de la rama v2 | Destino |
|---|---|---|
| WPF → servicio Windows | Cliente HTTP y pantallas parciales, TLS y servicio ensayados en Staging | Mantener WPF sin acceso a SQLite ni secretos de nube |
| SQLite cifrada | Ventas, caja, permisos temporales, outbox y restauración | Mantener el contrato y los IDs de negocio, tienda, operación y evento |
| Identidad | Firebase Auth Emulator y diario recuperable | Supabase Auth, vínculo de identidad verificable, MFA administrativo |
| Autoridad REST | Cloud.Api en Development y PostgreSQL local, migraciones 001–008 | API .NET sin estado detrás de HTTPS y Supabase Postgres con esquema privado |
| WebP | Objetos de prueba y adaptador Google simulado | Bucket privado de Supabase Storage y copia independiente |
| Reportes e IA | Pendientes de desarrollo | Reportes locales y consolidados. Asistente de lectura con datos agregados |

**Esta arquitectura requiere migrar los adaptadores y probarlos.** La compilación actual no inicia sesión contra Supabase. Se mantienen los dobles de prueba históricos hasta tener paridad. No configurar Firebase real, mezclar emisores en una instalación ni activar `Production`. Desarrollar y medir con datos ficticios.

## Arquitectura de referencia

```mermaid
flowchart LR
    subgraph Store["Sucursal · un escritor"]
        W[WPF] -->|HTTPS local| S[Servicio Windows .NET]
        S --> L[(SQLite cifrada)]
        L --> Q[Outbox y cola de fotos]
        S --> R[Reportes locales]
        L --> B[Respaldo cifrado externo]
    end
    S -->|Login y renovación online| A[Supabase Auth]
    S -->|JWT y permisos| C[Cloud.Api .NET]
    Q -->|Dispositivo y cursor| C
    C -->|JWKS y operaciones de cuenta| A
    C -->|Npgsql con TLS| P[(Supabase Postgres)]
    C -->|Objetos privados| F[Supabase Storage]
    C -->|Agregados autorizados| I[Asistente de lectura]
    P --> X[Exportación cifrada independiente]
    F --> X
```

Una sola solución y dos procesos de servidor. La API comercial sigue en .NET para reutilizar validaciones, migraciones, reglas de caja y pruebas. La compatibilidad con Windows depende de HTTPS y Npgsql. La decisión se apoya principalmente en la afinidad con PostgreSQL ya probado. Supabase ofrece también [biblioteca C#](https://supabase.com/docs/reference/csharp/introduction).

Un proyecto compartido por entorno y región de datos. Cada sucursal pertenece a un negocio. Aislar pruebas, piloto y producción, con secretos y respaldos separados. El modelo de costos representa **un solo proyecto productivo por escenario**. Evaluar [US East, Virginia](https://supabase.com/docs/guides/platform/regions) y una API de referencia en la costa este de EE. UU. desde Guatemala. Medir latencia API–BD, disponibilidad y residencia de datos antes de asignar región. Si el salto entre proveedores penaliza las transacciones SQL, acercar la API a la base y volver a cotizar.

## Identidad, permisos y aislamiento

1. Desactivar el alta pública. Dar de alta al primer administrador mediante un proceso controlado y auditado. La PC envía las credenciales por HTTPS a Supabase Auth desde LocalApi. Solo recibe la URL del proyecto y la clave publicable. La interfaz obtiene una sesión opaca local. Nunca entregar a la caja una clave secreta de Supabase, contraseña PostgreSQL o credenciales del almacén.
2. Login, cambio de cuenta, administración y extensión del permiso offline exigen conexión. Cloud.Api verifica el [JWT con claves asimétricas y JWKS](https://supabase.com/docs/guides/auth/jwts) del emisor configurado. Exigir firma, algoritmo permitido, emisor exacto, audiencia `authenticated`, vigencia, sujeto y sesión. Rechazar sesiones anónimas. Consultar la sesión activa y la membresía actual antes de conceder acceso, renovar o ejecutar acciones privilegiadas. Una firma válida por sí sola no demuestra vigencia de permisos. Rotar claves contemplando caché y tokens vigentes.
3. Guardar la relación única `(issuer, sub) → principal interno` en una tabla nueva. Una persona puede tener roles distintos en varias sucursales. Mantener varios Admin, Cashier y Viewer y la restricción del último administrador activo. Solo Admin asigna topes individuales de descuento y autoriza anulaciones y devoluciones. Exigir [MFA de nivel aal2](https://supabase.com/docs/guides/auth/auth-mfa) en el acceso de Admin y reautenticación reciente en operaciones sensibles online. Los valores de rol declarados por la UI, el correo y los metadatos editables por el usuario carecen de autoridad.
4. Serializar la [rotación del refresh token](https://supabase.com/docs/guides/auth/sessions) por sesión. Guardar el token nuevo en SQLite cifrada antes de la siguiente llamada de red, incluso si luego falla la autoridad de permisos. Renovar el JWT cerca del vencimiento. Comprobar la vigencia de permisos cada minuto sin rotar el token innecesariamente. Si se pierde la renovación sin posibilidad de recuperación segura, pedir login online. Sin contraseñas locales ni tokens en logs, respaldos o WPF.
5. Una sesión validada conserva su límite de 24 horas desde la última autorización online correcta. Un timeout, 429 o 5xx no lo extiende. Una revocación confirmada invalida la sesión en la siguiente comprobación. Mientras la PC esté aislada puede tardar hasta el vencimiento de la concesión. Auditar operaciones locales según la versión de permiso vigente y conciliar discrepancias al conectar.
6. Derivar el alcance de la membresía o credencial del dispositivo verificada. Contrastar negocio y sucursal de cada ruta, cuerpo y registro. Separar el proceso de administración de Auth, la ejecución comercial y el trabajo de respaldos. Restringir secretos por proceso y entorno. Aplicar límites por IP, usuario, negocio y dispositivo. Registrar cambios de permisos y dispositivos sin contraseñas, tokens ni contenido de fotos.
7. Planificar [SMTP propio](https://supabase.com/docs/guides/auth/auth-smtp) antes de invitar usuarios externos o recuperar cuentas por correo. El remitente predeterminado restringe destinatarios al equipo del proyecto. Usar correo de prueba local y cuentas ficticias durante el laboratorio.

### Barreras PostgreSQL

- Crear un esquema privado `pos` fuera de la Data API, revocar acceso y privilegios predeterminados a `PUBLIC`, `anon` y `authenticated` para los objetos del POS. [Deshabilitar la Data API](https://supabase.com/docs/guides/database/secure-data) si se accede únicamente por Npgsql. No alterar directamente las tablas administradas de Auth o Storage.
- Migraciones con una identidad separada del proceso de ejecución. Fijar `search_path` seguro antes de usar el SQL actual sin prefijos. Trasladar la inicialización DDL fuera del arranque ordinario de Cloud.Api. Mantener numeración, bloqueo y verificación de hashes. Crear migraciones adicionales sin editar las aplicadas.
- Rol de ejecución sin propiedad de tablas, DDL ni `BYPASSRLS`. Añadir [políticas de seguridad por fila (RLS)](https://supabase.com/docs/guides/database/postgres/row-level-security) con lectura y escritura restringidas y denegación si falta el contexto. Vincular parámetros validados de negocio y tienda con `set_config(..., true)` dentro de **cada** transacción, incluidas lecturas. En conexiones directas de Npgsql no presuponer que `auth.uid()` refleja al operador. Separar descubrimiento de membresías y verificación de dispositivos mediante consultas de privilegio mínimo. Probar fugas al reutilizar una conexión después de rollback.
- TLS con verificación de host y CA. Para procesos persistentes usar conexión directa si hay IPv6, o [Supavisor en modo sesión](https://supabase.com/docs/guides/database/connecting-to-postgres) para IPv4. Acotar la suma de pools de todas las réplicas, los trabajos y el despliegue simultáneo. Reservar inicialmente 30 % de conexiones para administración y servicios del proveedor. Ajustar tras medir saturación.

## Venta, reconexión y objetos

1. Un solo escritor de inventario por sucursal. La venta, cobro, detalle, movimientos, idempotencia y outbox se confirman en una transacción local. Impresión, nube, fotos, IA e informes trabajan fuera de esa transacción.
2. El servicio usa una credencial revocable por dispositivo, distinta de la sesión humana. La API verifica la autoridad, secuencia, esquema y hash. Persiste el evento y sus proyecciones antes del acuse. Repetir el mismo evento y contenido devuelve el acuse original. Un mismo ID con contenido diferente exige conciliación. Ante caída se conserva el orden y se reintenta con espera y variación aleatoria.
3. El pull confirma la página con su cursor y el inbox en una transacción SQLite. La restauración bloquea ventas hasta conciliar. Ante revocación del dispositivo suspender escrituras y conservar pendientes. Si una autoridad restaurada tiene un cursor menor, congelar el avance de esa tienda y reconciliar contra copias y eventos locales, incluidos los ya acusados. No reiniciar el cursor por conveniencia.
4. **Cambio de rendimiento pendiente.** Sustituir las dos llamadas en reposo por una consulta autenticada de cambios aproximadamente cada minuto con desfase aleatorio. Despertar al trabajador al confirmar la outbox y al recuperar conexión. Revisar la cola local periódicamente por si se pierde una señal. Drenar páginas seguidas cuando haya trabajo, conservar la comprobación de dispositivo en cada escritura y separar la revalidación de usuarios. Probar detección de revocación y demora del indicador de conexión. Objetivo de detección en reposo de aproximadamente un minuto, nunca prometer revocación instantánea offline.
5. Guardar solo referencias en SQL y eventos. El bucket [privado](https://supabase.com/docs/guides/storage/security/access-control) usa claves generadas por el servidor por negocio, sucursal y SHA-256 del WebP, hasta 160 KiB. Comprobar referencia activa, pertenencia, longitud, tipo, decodificación y hash antes de aceptar. [Crear sin sobrescribir](https://supabase.com/docs/guides/storage/uploads/standard-uploads), y ante duplicado comprobar los bytes existentes antes del acuse. Un error de autorización o red no prueba ausencia. Mantener descarga y reintentos independientes de ventas. Una clave secreta de servidor puede omitir RLS, así que se exige validar el alcance en Cloud.Api y probar accesos cruzados. Conservar objetos huérfanos hasta conciliar copias y referencias.

## Reportes e IA en el piloto

- Consultas locales de existencias, cierre por cajero, cobros, devoluciones y venta neta. Consolidar por negocio, sucursal, fecha comercial y moneda desde proyecciones reconciliadas, indicando último cursor y hora. El cajero consulta sus propios movimientos. Los agregados de negocio y las comparaciones entre cajeros exigen permiso administrativo en cada tienda incluida. Aplicar los mismos límites en las explicaciones de IA.
- La IA puede explicar variaciones de ventas y sugerir reposición con datos agregados. Las cantidades finales salen de consultas predefinidas y deterministas. El modelo carece de acceso a SQL, credenciales y herramientas de escritura. Excluir identificadores personales, fotos, tickets crudos y secretos. Tratar cualquier texto del catálogo como contenido sin autoridad.
- Laboratorio con respuestas simuladas o modelo local ya disponible. Cualquier llamada externa necesita una decisión posterior de proveedor, tratamiento de datos, presupuesto y límites. Aplicar cuotas técnicas de tokens, concurrencia y tiempo de espera. Si falta internet o presupuesto, los reportes y la caja siguen disponibles. Identificar explicaciones guardadas y la fecha de sus datos.

## Respaldo, escala y condiciones de salida

[Recuperación local](disaster-recovery.md) con clave independiente y copia externa cifrada. Una venta perdida junto con el único equipo antes de sincronizarse o copiarse no se puede reconstruir desde la nube. Medir antigüedad de la copia externa y el pendiente más antiguo.

Para la nube, el escenario presupuestado combina copias diarias Pro, exportación semanal cifrada fuera del proveedor, réplica diaria de objetos nuevos y recuperación puntual de siete días desde el escenario de 100 negocios. Supabase [excluye los archivos de Storage de la copia de PostgreSQL](https://supabase.com/docs/guides/platform/backups). El inventario de respaldo debe incluir configuración, identidades recuperables por un mecanismo soportado, roles, eventos, objetos y manifiestos verificados con claves separadas. Una exportación de tablas comerciales sola no recupera Auth. Ensayar en un entorno aislado antes de operar y periódicamente. Con una pérdida total de proveedor la copia externa semanal puede dejar hasta una semana por conciliar y hasta un día de objetos. Si el negocio exige menos, acortar el intervalo y recalcular. Definir y medir tiempos de recuperación antes de aceptar dinero real.

API sin estado, índices por negocio/tienda/cursor y límites de concurrencia independientes para caja, fotos y reportes. Medir p95, cola de pendientes, tiempo hasta acuse, errores 429/5xx, CPU, IOPS, conexiones, espacio, egress y restauración. Alertas operativas al 70 % y 80 % de cuota. Ensayar un pico de diez veces la media y reconexión simultánea después de un día de corte. Metas iniciales de p95 local inferior a 250 ms para confirmar una venta y acuse remoto inferior a 5 s con conexión estable y sin atraso. Son objetivos por comprobar. Una sola región no garantiza continuidad global. Si la carga o residencia lo exigen, distribuir negocios completos por región con un único primario por negocio y repetir pruebas y presupuesto.

## Secuencia de implementación sin contratar

1. Preparar [Supabase local](https://supabase.com/docs/guides/local-development) en Docker, aislado y reproducible, con Auth, Postgres, Storage y correo de prueba. Comprobar las migraciones en un esquema desechable. Verificar que un cliente con clave publicable no puede enumerar tablas ni objetos.
2. Generalizar `IFirebaseSignIn` y `FirebaseCredentials`. Sustituir `FirebaseSignIn`, `FirebaseAuthenticationHandler`, `FirebaseAccountProvider`, bootstrap, cambio y recuperación de contraseñas. Preservar los identificadores comerciales. Cambiar los campos acoplados al UID de Firebase en contratos y SQLite mediante versionado y migración aditiva. Invalidar sesiones del proveedor anterior en el corte.
3. El diario actual reserva un UID determinista. Supabase devuelve un sujeto propio. Reservar el principal interno y `OperationId`, asociar el intento con metadatos administrativos verificables y vincular el sujeto devuelto de manera única. Si se perdió la respuesta, reconciliar el alta comprobando esa asociación. Un correo coincidente exige invitación verificada. Nunca cambiar contraseñas al reintentar. Revalidar al administrador antes del commit. No importar credenciales del sistema antiguo.
4. Reemplazar `GoogleImageObjects` detrás de `IImageObjects`, probar duplicados, concurrencia, pérdida del acuse, acceso cruzado y restauración de archivos. Optimizar el sondeo, medir bytes reales y registrar indicadores técnicos.
5. Exigir paridad en integración con dos negocios, varias sucursales, dos administradores, permisos por cajero, renovación simultánea, sesión vencida, caída y revocación, ventas pendientes y restauración en otra PC. Retirar adaptadores, paquetes, emulador Firebase y configuración histórica del instalador y CI tras pasar las pruebas de reemplazo.
6. Validar reportes, IA aislada y pruebas Windows. Antes de cualquier piloto remoto se requiere autorización independiente para crear el proyecto, definir la región, custodia de claves, correo, alojamiento y controles de gasto. Mantener el bloqueo de producción hasta validar esos controles.
