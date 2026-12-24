# Sprint 01.1 — dependencias, publicación y CI

Rama `v2`, 24 de diciembre de 2026. Punto de partida `b88fa6c`. Continúa la [auditoría del Sprint 01](sprint-01.md). Se publicó solo la rama `v2`; no se desplegó, contrató ni publicó ningún paquete.

## Versión de .NET

[CVE-2026-128145](https://github.com/dotnet/runtime/security/advisories/GHSA-jhxf-6qff-p2jg) permite agotar la CPU con JSON manipulado. Afecta a .NET 10.0.0–10.0.15 y se corrige en 10.0.16, del 8 de diciembre de 2026, que en total resuelve 23 CVE. Las dos API reciben JSON, así que aplica al proyecto. No se analizó el alcance de los otros 22.

| | Antes | Ahora |
|---|---|---|
| Mínimo que exige `global.json` | SDK 10.0.400 | SDK 10.0.405 |
| .NET de las pruebas en la Mac | 10.0.15 | 10.0.16, en `.cache/dotnet` |
| .NET instalado en el sistema de la Mac | 10.0.15 | 10.0.15. Actualizarlo pide la contraseña de administrador |
| Una compilación con un .NET más antiguo | Arrancaba | Se niega a arrancar |
| Paquetes de Windows | Exigían SDK 10.0.405, sin mirar el resultado | Se comprueba el .NET integrado al construir, tras instalar y en el proceso del servicio |

[Cómo se mantiene](../security.md#versión-de-net).

## Vulnerabilidades por situación

| Situación | Componente | Evidencia y decisión |
|---|---|---|
| Confirmada y aplicable, corregida | .NET 10.0.15 en las compilaciones del proyecto | Actualizado a 10.0.16 |
| Confirmada y aplicable, sin corregir | ZIP de la publicación preliminar v2.0.0-alpha.1 | Lleva .NET 10.0.13 en la vista previa, el backend de desarrollo y la herramienta de claves; le faltan también las correcciones de 10.0.14 y 10.0.15. Retirarlo exige autorización |
| Confirmada y aplicable, sin corregir | MSI de ensayo del 29 de noviembre, artefacto de Actions | Lleva .NET 10.0.15. Caduca el 27 de febrero de 2027. Borrarlo exige autorización |
| Corregida | `Microsoft.Bcl.Cryptography` | Fijada en 10.0.16 desde el Sprint 01 |
| Afectada, sin exposición demostrada | `SQLite3MC.PCLRaw.bundle` 2.6.1 | [GHSA-r3rv-3mw2-rv5c](https://github.com/utelle/SQLite3MultipleCiphers/security/advisories/GHSA-r3rv-3mw2-rv5c) exige enlazar libsodium en el mismo binario, que este proyecto no usa. El aviso excluye las DLL de Windows y el cifrado de la base |
| Afectada, sin exposición demostrada | Imágenes Docker de Supabase | Hay avisos publicados en las cinco; críticos en Kong, Mailpit y PostgreSQL. Solo corren en local y en CI, enlazadas a loopback y con datos ficticios |
| Pendiente de investigar | Los mismos componentes en un Supabase alojado | Depende de las versiones del proveedor. Revisar antes de contratar |

`dotnet list package --vulnerable --include-transitive` no encontró paquetes vulnerables en ninguna de las dos soluciones, y osv-scanner 2.8.1 tampoco en los `packages.lock.json`.

## Revisión de secretos

Se revisó cada commit antes de publicarlo, incluidos los intermedios, porque el repositorio es público.

- gitleaks 8.30.1 sobre el rango publicado, el árbol de `v2` y los registros de CI: sin hallazgos.
- Los secretos generados en esta Mac se buscaron por valor en el rango: ninguno aparece.
- El rango no contiene archivos `.env`, claves, certificados, bases, respaldos, compilaciones ni `node_modules`.

## GitHub Actions

| Ejecución | Commit | Linux local | Linux con Supabase | Windows |
|---|---|---|---|---|
| [51663920772](https://github.com/alexmatzar/Agropecuaria-CM/actions/runs/51663920772) | `0146f8c` | 151 superadas | Falló: el registro de Amazon limitó la descarga de imágenes | 154 superadas y ensayo del MSI |
| [51665159377](https://github.com/alexmatzar/Agropecuaria-CM/actions/runs/51665159377) | `559f134` | 151 superadas | Falló: el puerto 56432 estaba ocupado en el runner | 154 superadas y ensayo del MSI |
| [51667072863](https://github.com/alexmatzar/Agropecuaria-CM/actions/runs/51667072863) | `85da9c2` | 151 superadas | 75 superadas | 154 superadas y ensayo del MSI |

La tercera ejecución pasó completa en 7 min 20 s. El ensayo del MSI en el runner cubre instalación, cuenta virtual, HTTPS, ACL, respaldo, rotación TLS, actualización de 0.2.7 a 0.2.8, rechazo de versión anterior y vuelta atrás con ventas pendientes intactas. No sustituye la prueba en la computadora del negocio, y el certificado de firma es de prueba.

- **Runners:** estándar (`ubuntu-latest`, `windows-latest`), [gratuitos en repositorios públicos](https://docs.github.com/en/billing/concepts/product-billing/github-actions).
- **Artefactos:** GitHub no declara si su almacenamiento es gratuito en repositorios públicos. No se suben salvo que la variable `UPLOAD_ARTIFACTS` del repositorio valga `true`. Los tamaños y hashes quedan en el resumen de cada ejecución, que no consume almacenamiento.
- **Artefactos anteriores:** quedan 20, con 1,52 GB. Caducan entre el 1 de enero y el 21 de marzo de 2027.
- **Permisos y acciones:** el token solo lee el código, no hay secretos configurados y las cuatro acciones externas están fijadas por hash, comprobado contra su etiqueta.

## Limpieza de Firebase

Se borró `tools/firebase/node_modules` (252 MB, dependencias generadas) con autorización del responsable. Antes se comprobó que Git la ignora, que no era un enlace, que ningún proceso ni script la usaba y que CI pasa sin ella; después, `scripts/check.sh` volvió a pasar. `.data/firebase-auth` se conserva hasta que el responsable decida.

## Auditoría final

Cuatro revisores independientes leyeron los cambios: código, secretos, CI y documentación. Otros tres intentaron refutar los hallazgos de los tres últimos. Ninguno crítico.

| Severidad | Hallazgo | Estado | Corrección |
|---|---|---|---|
| MEDIA | La integración con Supabase no llegaba a ejecutarse en GitHub: el registro de Amazon rechazó la descarga por límite de datos y, después, un puerto fijo estaba ocupado | Corregido | Mismas imágenes por digest desde `ghcr.io`; puertos por debajo de 32768 |
| MEDIA | Este registro y las guías omitían paquetes antiguos vulnerables y pasos para subir el mínimo de .NET | Corregido | — |
| BAJA | Las contraseñas locales de `pos_owner` y `pos_app` quedaban en `pg_stat_statements` | Corregido | La sesión que las asigna no se registra. Comprobado con un entorno nuevo: cero coincidencias |
| BAJA | Un fallo al limpiar tras el ensayo del MSI ocultaba el error original | Corregido | El error se escribe antes de limpiar |
| BAJA | El script de vista previa podía crear su carpeta fuera del repositorio | Corregido | La ruta relativa parte del repositorio |
| BAJA | `.cache/dotnet` desactualizado tapaba un SDK más nuevo del sistema | Corregido | Dos scripts dejaron de anteponerlo; la guía indica renovarlo o borrarlo |
| BAJA | Guías que describían como pendiente lo ya ensayado, o como descargable lo que ya no se ofrece | Corregido | — |
| INFORMATIVA | Construir el MSI fuera de GitHub Actions no comprueba antes las dependencias contra los `packages.lock.json` | Aceptado | [Deuda](../roadmap.md#deuda-técnica-registrada). En GitHub Actions sí se comprueba |
