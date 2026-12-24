# Sprint 01.2 — seguridad y entorno de desarrollo

Rama `v2`, 24 de diciembre de 2026. Punto de partida `3980266`. Continúa la [auditoría del Sprint 01.1](sprint-01.1.md). Se publicó solo la rama `v2`. No se desplegó, contrató ni publicó ningún paquete, y Production sigue bloqueado.

La revisión del material histórico de la v1 se hizo en modo de solo lectura y se entregó al responsable fuera de este repositorio público.

## Paquetes vulnerables retirados

Tres archivos llevaban un .NET con vulnerabilidades corregidas después. Se borraron uno a uno por su identificador, tras comprobar nombre, fecha, tamaño, SHA-256 y contenido.

| Archivo | Origen | .NET | Identificador | SHA-256 |
|---|---|---|---|---|
| `Agropecuaria-CM-2.0.0-alpha.1-windows-x64-preview.zip` | Publicación v2.0.0-alpha.1 | 10.0.13 | 699734105 | `40a6f6d4…67b2` |
| El `.sha256` de ese ZIP | Publicación v2.0.0-alpha.1 | — | 699734106 | `ab279d13…` |
| `windows-service-msi` | Artefacto de Actions, ejecución 46316874030 | 10.0.15 | 15332084404 | `3be53842…60ae` |

Los tres responden 404. La publicación, su imagen, las etiquetas, las ramas y las ejecuciones siguen intactas. La descripción de la publicación todavía invita a descargar el ZIP: editarla no estaba autorizado.

Se abrieron los otros 19 artefactos: todos los paquetes llevan .NET 10.0.16. Caducan entre el 1 de enero y el 21 de marzo de 2027. Seis ZIP comparten nombre y dos compilaciones distintas del MSI comparten versión, de ahí el [identificador de compilación](../versioning.md#identificar-una-compilación).

## Dependencias

La [tabla completa](sprint-01.2-vulnerabilidades.csv) tiene una fila por cada aviso crítico o alto: versión instalada y corregida, condiciones, función afectada, exposición en desarrollo, CI y producción futura, recomendación, riesgo residual, evidencia y fuente oficial.

### .NET

.NET 10.0.16 corrige 23 vulnerabilidades. El Sprint 01.1 analizó una; aquí están las otras 22, sobre compilaciones con .NET 10.0.15 o anterior:

| Situación | Cantidad | Detalle |
|---|---:|---|
| Aplicables | 2 | [CVE-2026-136570](https://github.com/dotnet/runtime/security/advisories/GHSA-mr7c-36pq-2g89), alta: agota memoria con JSON manipulado. [CVE-2026-133296](https://github.com/dotnet/aspnetcore/security/advisories/GHSA-c5hg-8685-jpp7), baja: conexiones HTTP/2 lentas contra el servicio de Windows, solo desde la misma PC |
| Presentes, sin uso en el proyecto | 15 | Incluyen las dos de MsQuic ([CVE-2026-135352](https://github.com/dotnet/runtime/security/advisories/GHSA-xgmw-vgg5-rr4v), crítica, y [CVE-2026-139922](https://github.com/dotnet/runtime/security/advisories/GHSA-g8h8-gjm6-rcx9), alta): nada abre conexiones QUIC |
| No aplicables | 5 | Paquetes o componentes que el proyecto no instala |

`v2` ya exige la versión corregida. MsQuic también forma parte de Windows: la computadora del negocio necesita las actualizaciones de Windows de diciembre de 2026.

### NuGet

osv-scanner no encontró paquetes vulnerables en los 12 `packages.lock.json`.

## Imágenes Docker

Las cinco están fijadas por digest en [compose.yaml](../../tools/supabase/compose.yaml) y existen para amd64 y arm64. Solo corren en local y en CI, enlazadas a `127.0.0.1` y con datos ficticios.

| Imagen | Versión | Cambio | Avisos críticos | Avisos altos | Aplicables |
|---|---|---|---:|---:|---|
| PostgreSQL | 17.12.0.012 | Ninguno: es la 17.x más nueva | 8 | 73 | 0 |
| Auth | 2.200.0 | Ninguno | 0 | 6 | 1 |
| Storage | 1.112.34 | Ninguno: la 1.112.46 conserva los mismos avisos | 0 | 39 | 0 |
| Kong | 3.9.5 | Antes 2.8.1 | 19 | 66 | 2, mitigadas |
| Mailpit | 1.35.1 | Antes 1.31.3 | 0 | 3 | 0 |

- **Auth, [CVE-2026-32286](https://github.com/advisories/GHSA-jqcq-xjh3-6g23), sin corrección publicada.** Un PostgreSQL malicioso puede tumbar una petición de Auth. Exige controlar nuestra propia base, así que se acepta para desarrollo.
- **Kong, [CVE-2026-118899](https://my.f5.com/manage/s/article/K000163930) y [CVE-2026-97629](https://my.f5.com/manage/s/article/K000162606).** Afectan a conexiones TLS. Kong abría por defecto el puerto 8443 dentro de la red de Docker sin que nadie lo usara; ahora solo escucha en el 8000.
- **Kong según el escáner y según la revisión manual.** El escáner baja de 96 avisos a 1, pero no ve lo que Kong lleva compilado dentro: nginx, OpenSSL, LuaJIT, PCRE2 y libexpat. A mano se añadieron 84. No hay una versión más nueva que la 3.9.5, y su OpenSSL 3.2 no recibe correcciones desde noviembre de 2025. No debe exponerse a una red.
- **PostgreSQL 17.12 no tiene vulnerabilidades propias pendientes.** Corrige [CVE-2026-120154](https://www.postgresql.org/support/security/CVE-2026-120154/), que permitía leer filas a pesar de la seguridad por fila. El aislamiento entre negocios depende de ella, así que un Supabase alojado debe usar 17.12 o posterior.
- **Lo que cambiaría la evaluación:** activar TLS o crear las extensiones `pg_net`, `http` o `postgis` en PostgreSQL, ejecutar `npm` dentro del contenedor de Storage o añadir rutas a Kong.

Storage, Kong y Mailpit corren además sin capacidades de Linux, y Kong ya no envía estadísticas a su fabricante. Los datos del entorno de pruebas quedaron idénticos tras recrear los contenedores.

Alcance de la revisión: una segunda pasada completa en Storage y por muestreo en Kong y Auth. Los avisos de PostgreSQL y Mailpit tienen una sola. No se ejecutó código de explotación.

## SQLite3MC

**Decisión: seguir en `SQLite3MC.PCLRaw.bundle` 2.6.1 y no actualizar a 2.8.0 en este sprint.**

- **El aviso no afecta al proyecto.** [GHSA-r3rv-3mw2-rv5c](https://github.com/utelle/SQLite3MultipleCiphers/security/advisories/GHSA-r3rv-3mw2-rv5c), medio, exige enlazar libsodium en el mismo binario. Excluye las DLL de Windows y el cifrado de la base.
- **Actualizar puede dañar datos sin avisar.** Las [notas de la versión 2.6.1](https://github.com/utelle/SQLite3MultipleCiphers/releases/tag/v2.6.1) documentan un desbordamiento del contador de ChaCha20 en el código acelerado. Alrededor de una de cada 67 millones de páginas escritas queda cifrada de otra forma, y las versiones 2.7.0 y posteriores la leen mal sin que la autenticación lo detecte. Mientras se lea y escriba con la 2.6.1 acelerada no hay diferencia.
- **Se reprodujo con páginas sintéticas.** La 2.8.0 devolvió datos distintos y `PRAGMA integrity_check` respondió `ok`. Las bases normales se leen igual en ambos sentidos, y una clave incorrecta o ausente falla en las dos versiones.
- **Bases de desarrollo:** 19 archivos y 4.631 páginas revisadas, ninguna afectada.

Procedimiento para actualizar, antes de la primera instalación en un negocio y también sobre cada respaldo:

1. Detener el servicio y ejecutar `PRAGMA wal_checkpoint(TRUNCATE)` con la 2.6.1. Trabajar sobre una copia.
2. Buscar páginas afectadas. No hace falta la clave: en cada página de 4096 bytes, `c` es el entero de 32 bits sin signo, en orden little-endian, de la posición 4076, combinado por XOR con el número de página. Está afectada si `((c + 1) mod 2^32) + 64 > 2^32`.
3. Si hay alguna, ejecutar `VACUUM` con la 2.6.1 y repetir la búsqueda hasta que no quede ninguna.
4. Abrir con la versión nueva y comparar el contenido de cada tabla con el que lee la 2.6.1. `integrity_check` no basta.

## Compilación y depuración

| | Resultado |
|---|---|
| SDK y runtime efectivos | 10.0.405 y 10.0.16, en `.cache/dotnet`. Los del sistema se conservan |
| Depurar LocalApi y Cloud.Api en VS Code | Comprobado en una sesión real con C# Dev Kit: se detuvo en los puntos de interrupción de las dos API con .NET 10.0.16. Antes terminaba con el código 150 |
| Ejecutar pruebas desde el explorador de VS Code | Pendiente. Las encuentra, pero la ejecución automatizada no llegó a terminar. La tarea `test` funciona |
| WPF | Solo compila en la Mac. Se ejecuta en Windows |
| Paquetes de Windows | Publicar exige los `packages.lock.json`, también fuera de GitHub Actions. Un paquete NuGet alterado se rechaza con NU1403 |

## Limpieza de Firebase

Se borró `.data/firebase-auth`: tres archivos del emulador con diez cuentas, todas ficticias. Nada del proyecto lo usaba. Se conservó `.data/firebase-project.json`, porque no pertenece al emulador.

## GitHub Actions

| Ejecución | Commit | Linux local | Linux con Supabase | Windows |
|---|---|---|---|---|
| [51681742365](https://github.com/alexmatzar/Agropecuaria-CM/actions/runs/51681742365) | `87b4c2b` | 151 superadas y 5 de costos | 75 superadas | 154 superadas y ensayo del MSI |

Incluye las imágenes nuevas, la publicación con dependencias bloqueadas y los paquetes con identificador. No subió ningún artefacto. Los commits posteriores cierran el puerto 8443 y añaden documentación. El ensayo en el runner no sustituye la prueba en la computadora del negocio, y el certificado de firma es de prueba.

Las cuatro acciones externas no tienen avisos publicados y sus hash coinciden con sus etiquetas.

Los runners estándar son [gratuitos en repositorios públicos](https://docs.github.com/en/billing/concepts/product-billing/github-actions). La documentación solo describe cuotas de almacenamiento para repositorios privados y no afirma que los artefactos de uno público sean gratuitos, así que `UPLOAD_ARTIFACTS` sigue sin activar.

## Riesgos por situación

| Situación | Riesgo |
|---|---|
| Corregidos | .NET anterior a 10.0.16 en compilaciones y paquetes publicados. Kong 2.8.1 y Mailpit 1.31.3. Publicar para Windows sin comprobar las dependencias. Paquetes distintos con el mismo nombre |
| Mitigados | Las dos vulnerabilidades TLS de Kong. Contenedores con privilegios que no necesitaban |
| Aceptados para desarrollo | CVE-2026-32286 en Auth. Los avisos presentes sin exposición en las cinco imágenes. SQLite3MC 2.6.1. Los 19 artefactos antiguos, hasta que caduquen |
| Pendientes de decisión del responsable | El texto de la publicación v2.0.0-alpha.1. Instalar .NET 10.0.16 en el sistema de la Mac. `.data/firebase-project.json`. Activar o no `UPLOAD_ARTIFACTS` |
| Bloquean producción | Actualizar SQLite3MC con su procedimiento. Confirmar con el proveedor las versiones de PostgreSQL, Auth, Storage y su puerta de entrada. Las actualizaciones de Windows de diciembre de 2026 en la computadora del negocio. La [deuda registrada](../roadmap.md#deuda-técnica-registrada) |

## Auditoría final

Los cambios se revisaron con criterio Ponytail (corrección, seguridad, carga, pruebas y tamaño). **La revisión independiente queda pendiente:** esta la hizo quien escribió los cambios.

| Severidad | Hallazgo | Estado | Corrección |
|---|---|---|---|
| MEDIA | Kong escuchaba TLS en un puerto que nadie usa, con dos vulnerabilidades altas alcanzables desde la red de Docker | Corregido | Solo escucha en el 8000 |
| MEDIA | Con una carpeta `obj` previa, la publicación aceptaba sin avisar un paquete NuGet alterado | Corregido | La restauración se fuerza y se rechaza con NU1403 |
| BAJA | Publicar para Windows modificaba cinco `packages.lock.json` y rompía la siguiente restauración | Corregido | Los archivos ya incluyen `win-x64` |
| BAJA | Los perfiles de VS Code apuntan al ejecutable de Mac y Linux | Aceptado | Un comentario indica que en Windows termina en `.exe` |
| INFORMATIVA | El identificador de compilación y las dependencias bloqueadas no tienen prueba automática propia | Aceptado | GitHub Actions los ejercita en cada cambio |
