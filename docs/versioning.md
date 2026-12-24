# Versiones y repositorio

Un monorepositorio coordina Domain, Application, Infrastructure, Contracts, LocalApi, Cloud.Api, Client, WPF y pruebas. Separar procesos y dependencias no exige separar repositorios.

- v1.0.0 conserva el commit WinUI original. main permanece como referencia v1.
- v2 contiene el código nuevo en la raíz y mantiene la v1 como antecesor de Git.
- 2.0.0-alpha.1 es una versión preliminar de backend y vista previa WPF. No es una entrega de producción.

La rama v2 reemplaza el árbol antiguo en esa rama; no copia bin, obj, bases, certificados ni caches. El código de v1 sigue disponible en main y en su etiqueta. No se reescribe el historial ni se usa force-push.

VERSION y Directory.Build.props identifican la versión. GitHub Actions verifica backend y Windows y construye un ZIP autocontenido de vista previa. El paquete de la publicación preliminar v2.0.0-alpha.1 [se retiró](windows-testing.md).

## Identificar una compilación

La versión dice qué código es; el identificador dice qué compilación. Dos compilaciones de la misma versión producen archivos distintos, así que cada paquete lleva los dos datos:

| Origen | Identificador | Ejemplo |
|---|---|---|
| GitHub Actions | `ci<ejecución>.<intento>-<commit>` | `ci24.1-3980266ddb58` |
| Un equipo | `local<fecha UTC>-<commit>` | `local20261224224222-3980266ddb58` |

Un paquete local termina en `-modificado` si había cambios sin confirmar; no debe distribuirse.

- **MSI:** `Agropecuaria-CM-Backend-Staging-<versión>-<identificador>-x64.msi`. Windows lo muestra también en los comentarios del programa instalado.
- **ZIP de vista previa:** `Agropecuaria-CM-<versión>-<identificador>-windows-x64-preview.zip`, y en el campo `Build` de su `manifest.json`.
- **Ejecutables:** su versión de producto termina en `+<commit completo>`.

El identificador no interviene en las actualizaciones. Windows Installer y `Update-Backend.ps1` comparan solo la versión de tres números del MSI, que debe subir con `-PackageVersion` para reemplazar una instalación.

La instalación del negocio se actualizará mediante paquetes firmados y migraciones coordinadas en una etapa posterior. Un push no modifica automáticamente una instalación del cliente.
