# Seguridad — backend local e identidad central

La nube usa [Supabase según ADR 005](cloud-supabase.md), verificada en local. [ADR 003](cloud-identity.md) define la autoridad central de permisos, el segundo factor y la sesión offline limitada. Cifrado y recuperación de datos permanecen en [ADR 002](backend-security.md); su elección anterior de contraseñas locales queda sustituida. Se conserva el bloqueo de producción en ambos hosts hasta validar despliegue, PostgreSQL, Windows y TLS.

## Barreras actuales de desarrollo

El servicio escucha solo IPv4 loopback. Las rutas de negocio requieren sesión de operador y política de autorización; `/health`, login, registro del segundo factor y recuperación son las únicas rutas públicas; las de credenciales comparten un límite de 20 intentos por minuto. No se habilita CORS ni acceso LAN. Las rutas SQL usan parámetros. Las cantidades y los precios se validan antes de escribir; se comprueba stock en la misma operación de actualización. Los secretos y datos locales están excluidos de Git.

HTTP loopback es exclusivamente de desarrollo. Las sesiones identifican operadores, caducan y son revocables; una baja remota durante desconexión solo se observa al revalidar o vencer el plazo offline (máximo 24 horas desde la última validación). Login y gestión de usuarios requieren conexión. El host rechaza Production mientras faltan TLS, identidad/ACL e instalador validados. WindowsServices permite alojar el proceso, pero no constituye un despliegue protegido ya terminado.

La replicación comercial usa una credencial diferente por dispositivo, guardada dentro de SQLite cifrada y como hash en PostgreSQL. El servidor verifica alcance y estado en cada operación; una sola autoridad escribe por sucursal. El equipo solo se considera revocado si lo afirma la autoridad con su propia marca: un 401 o 403 de un proxy es una caída y no detiene las ventas. Registro/reemplazo requieren Admin online y quedan auditados. Un error de revocación conocido suspende escrituras; un equipo offline conserva pendientes hasta reconectar y no puede recibir una revocación instantánea. Ver [ADR 004](database-sync.md).

La PC del negocio controla su fecha, así que el plazo sin conexión se mide con un contador propio; [qué cubre y qué no](offline-session-security.md). Cloud.Api tiene [límites por IP, negocio, dispositivo y persona](rate-limiting.md). El segundo factor de un administrador solo cuenta después de [confirmarlo desde su correo](cloud-identity.md#segundo-factor-y-recuperación).

## Versión de .NET

`global.json` fija el SDK mínimo corregido, hoy 10.0.405 con .NET 10.0.16. CI instala el último parche de esa misma serie. Tras un aviso de seguridad:

1. Subir la versión en `global.json`.
2. Subir en `Directory.Packages.props` los paquetes que el aviso nombre y regenerar los `packages.lock.json` con `dotnet restore --force-evaluate`.
3. Renovar o borrar `.cache/dotnet`, si existe.

- **Una compilación no arranca con un .NET más antiguo que el parche de su SDK.** El error indica la versión que falta (`TargetLatestRuntimePatch` en `Directory.Build.props`).
- **Los paquetes de Windows llevan su propio .NET.** Actualizar la PC no los corrige: hay que reconstruirlos y volver a instalarlos. Los scripts de publicación rechazan un paquete cuyo .NET no coincida con el del SDK, y el ensayo del MSI comprueba además lo instalado y el proceso en ejecución (`scripts/windows-runtime.ps1`).
- **Lo que se empaqueta coincide con los `packages.lock.json`.** Los scripts de publicación rechazan un paquete NuGet con otro contenido, dentro y fuera de GitHub Actions.
- **En una Mac,** lo normal es el [instalador oficial](https://dotnet.microsoft.com/download/dotnet/10.0), que convive con versiones anteriores. Sin permisos de administrador, y con cualquier .NET 10 ya instalado, basta extraer el archivo `.tar.gz` oficial en `.cache/dotnet`: los scripts, los comandos del SDK y la depuración de VS Code lo usan. Lo que se ejecute a mano con `dotnet archivo.dll` usa en cambio el .NET del sistema.

## Aislamiento entre negocios

Cuatro barreras independientes. La primera es suficiente en operación normal; las demás limitan el daño si falla.

1. **Alcance derivado.** Negocio y sucursal salen de la membresía o de la credencial del dispositivo. Los de la ruta o del JSON se contrastan, nunca autorizan.
2. **Consultas con alcance.** Claves primarias, foráneas y filtros incluyen negocio y sucursal.
3. **Seguridad por fila.** La [migración 009](../src/Agropecuaria.Cloud.Infrastructure/Migrations/009_isolation.sql) la activa en todas las tablas del esquema. `pos_app` no es dueño y no puede omitirla; `pos_owner` sí, y por eso nunca atiende solicitudes. Cada transacción fija su alcance con `set_config(…, true)`; sin alcance no se lee ni escribe ninguna fila, y el valor desaparece con el commit o el rollback, también con conexiones reutilizadas.
4. **Privilegio mínimo.** El esquema `pos` no es accesible para los roles públicos de Supabase.

| Credencial | Puede | Dónde vive |
|---|---|---|
| `pos_owner` | Migraciones, primer propietario, vínculo de identidades y retiro del segundo factor del único administrador | Solo durante esos comandos |
| `pos_app` | Leer y escribir filas bajo RLS. Sin DDL, propiedad ni `BYPASSRLS` | Cloud.Api |
| Clave secreta de Supabase | Administrar cuentas y objetos | Cloud.Api |
| Clave publicable | Iniciar sesión | Equipos de caja |
| Secreto de dispositivo | Enviar y recibir eventos de su sucursal | SQLite cifrada; hash en PostgreSQL |

La clave secreta de Supabase **omite RLS** en Auth y Storage. Por eso Cloud.Api comprueba siempre el alcance antes de tocar una cuenta o un objeto.

Los registros no contienen contraseñas, tokens, códigos ni claves; una prueba de integración revisa la salida completa de los procesos y la auditoría buscando esos valores.

## Diseño de producción

1. Identidad de servicio dedicada con permisos mínimos; nunca depender de que el cajero tenga privilegios administrativos.
2. SQLite y sus archivos auxiliares en una carpeta de datos con ACL para la identidad del servicio. WPF no recibe ruta ni clave de la base.
3. Proveedor SQLite cifrado mantenido, elegido por soporte, licencias y bibliotecas nativas Windows/macOS ARM64. No se comprarán licencias automáticamente. SQLite normal no cifra archivos; el parámetro Password no añade cifrado por sí solo. [Microsoft](https://learn.microsoft.com/en-us/dotnet/standard/data/sqlite/encryption).
4. Clave aleatoria por instalación y protección del secreto bajo la identidad apropiada del servicio. La API de protección del sistema no elimina la necesidad de un mecanismo de recuperación al cambiar de equipo.
5. Comunicación local autenticada y cifrada; aprovisionar certificado y confianza durante instalación. No usar certificados de desarrollo ni desactivar validación TLS.
6. Usuarios/cajeros con autorización en cada caso de uso; política explícita para sesión sin internet, bloqueo, caducidad y revocación diferida.
7. Credencial independiente para dispositivo/nube, asociada a negocio y sucursal por el servidor. No confiar en TenantId recibido en JSON para autorizar acceso.
8. Nube con autorización por recurso, pruebas de aislamiento entre negocios, rotación de credenciales, límites de carga y logs sin datos sensibles.
9. Instalador y actualizaciones firmados; migración de datos coordinada entre versiones de servicio, UI y contratos.
10. Respaldos cifrados fuera del equipo, retención, gestión de claves y restauraciones ensayadas.

El código compilado no es secreto inexpugnable. Un administrador de la máquina puede inspeccionar procesos y acceder a material descifrado durante uso; ofuscación o un servicio no eliminan ese límite. El diseño protege frente a usuarios sin privilegios, pérdida de archivos/disco, accesos remotos y fallos operativos según controles implementados y probados.

## Decisiones que faltan antes de usar datos reales

Validar en Windows DPAPI bajo la identidad real del servicio y ACL; aprovisionar TLS; revisar recuperación operativa y custodia de material; validar región de Supabase y objetivos de recuperación; validar hardware. La variante elegida es SQLite3 Multiple Ciphers con su distribución mantenida por el proyecto. Ninguna credencial del sistema antiguo se importa a esta base.

Las distribuciones oficiales .NET de SQLCipher tienen condiciones comerciales. Los bundles públicos `e_sqlcipher` son de terceros y no cuentan con soporte de Zetetic; se evita integrarlos automáticamente como si fueran la opción oficial. [Proveedor SQLCipher](https://www.zetetic.net/sqlcipher/sqlcipher-for-dotnet/).
