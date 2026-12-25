# Supabase local

Auth, PostgreSQL, Storage y correo de prueba en Docker, sin cuentas, proyectos remotos ni costos. Todo escucha solo en `127.0.0.1`. Usar datos ficticios. Que algo funcione aquí no prueba una nube desplegada.

## Dos entornos separados

| | Desarrollo | Pruebas |
|---|---|---|
| Comandos | `bash scripts/supabase-local.sh …` | `bash scripts/supabase-local.sh --test …` |
| API · PostgreSQL · correo | 26421 · 26422 · 26424 | 26431 · 26432 · 26434 |
| Volúmenes Docker | `agropecuaria-cm-dev_*`, persistentes | `agropecuaria-cm-test_*`, desechables |
| Borrado | No hay comando. Es deliberado | `--test reset-test` |

Los puertos se fijan en el primer `init` y no cambian después: un entorno creado antes del 24 de diciembre de 2026 conserva los suyos, 5642x o 5643x. `status` muestra los que usa. Para elegir otros, definir `AGRO_SUPABASE_PORT_BASE` o `AGRO_SUPABASE_TEST_PORT_BASE` antes de crearlo, por debajo de 32768 para que el sistema no los ocupe con conexiones salientes. Los secretos son aleatorios, se crean una sola vez en `.data/supabase/<entorno>/` con permisos de usuario y nunca se imprimen ni se versionan. Los contenedores y volúmenes llevan la ruta de esta carpeta como etiqueta: el script se niega a operar sobre los de otra copia del repositorio, y a generar secretos nuevos si encuentra volúmenes sin los suyos.

## Preparar desde cero

Requisitos: Docker Desktop, SDK de .NET según `global.json`, Node 24 o posterior. Probado en macOS ARM64. La primera descarga ocupa alrededor de 3 GB de imágenes.

```bash
bash scripts/supabase-local.sh start
bash scripts/supabase-local.sh status
bash scripts/supabase-local.sh migrate
```

`start` incluye `init`. Espera a que todo responda, crea los roles `pos_owner` y `pos_app`, crea el bucket privado `product-images` y comprueba que ningún puerto quedó fuera de loopback.

| Comando | Para qué |
|---|---|
| `init`, `start`, `stop`, `status`, `logs [servicio]` | Ciclo de vida. `stop` conserva los datos |
| `migrate` | Aplica las migraciones numeradas con `pos_owner` |
| `seed [ventas]` | Crea un negocio ficticio nuevo a través de las API |
| `test [filtro]` | Pruebas de integración, siempre en el entorno de pruebas |
| `measure [ventas]` | Repite las mediciones de [sincronización](sync-performance.md), unos cinco minutos |
| `reconcile [ventas]` | Mide una cola retenida por la baja del cajero, su [decisión](financial-reconciliation.md) y la entrega con límites estrictos, menos de un minuto con 100 |
| `psql [argumentos]` | Consola administrativa de PostgreSQL |
| `bootstrap-owner`, `link-identities` | Primer propietario y vínculo de cuentas anteriores ([migración](supabase-migration.md)) |
| `reset-admin-mfa` | Retira el segundo factor del [único administrador](cloud-identity.md#segundo-factor-y-recuperación). Más cómodo con `cloud-dev.sh reset-admin-mfa` |
| `exec <comando>` | Ejecuta un proceso con la configuración de Cloud.Api |

El correo de recuperación llega a Mailpit, en la dirección que imprime `start`. No sale de la Mac.

## Crear datos y abrir las API

```bash
bash scripts/supabase-local.sh seed 25
```

Cada ejecución crea un negocio distinto y una carpeta nueva en `.data/supabase/dev/demo/<id>` con su base cifrada, su clave de recuperación y `demo.json`, que guarda las tres cuentas ficticias, el secreto TOTP del administrador y la frase maestra. No sobrescribe negocios anteriores ni toca `.data/local.secure.db`.

En una terminal, la autoridad central:

```bash
bash scripts/cloud-dev.sh authority
```

En otra, la caja ficticia. Al arrancar pide la frase `master` de `demo.json`:

```bash
export AGROPECUARIA_WORKSPACE="$PWD/.data/supabase/dev/demo/<id>"
bash scripts/cloud-dev.sh api-cloud
```

En una tercera, entrar y consultar. `login` calcula el código TOTP e imprime un token local, válido solo contra esta API:

```bash
DEMO=".data/supabase/dev/demo/<id>"; API=http://127.0.0.1:5187
TOKEN=$(node tools/supabase/demo.mjs login "$DEMO" admin)
curl -s "$API/api/products" -H "Authorization: Bearer $TOKEN"
```

Las cuentas de la semilla ya están activadas. En una instalación propia, la primera entrada de cada administrador pide además el [código que llega a su correo](cloud-identity.md#segundo-factor-y-recuperación): aquí, a Mailpit.

Para usar una instalación propia en vez de la semilla, en una terminal nueva o tras `unset AGROPECUARIA_WORKSPACE`: `bash scripts/setup-security.sh`, `bash scripts/cloud-dev.sh bootstrap-owner`, `authority` y `api-cloud`.

Una segunda instalación en la misma Mac usa otra carpeta de trabajo y otro puerto. Los guiones respetan `AGROPECUARIA_WORKSPACE`:

```bash
export AGROPECUARIA_WORKSPACE="$HOME/caja-2" LocalApi__Port=5190
mkdir -p "$AGROPECUARIA_WORKSPACE"
bash scripts/setup-security.sh
bash scripts/cloud-dev.sh enroll
bash scripts/cloud-dev.sh api-cloud
```

## Usuarios y permisos

Un equipo tiene una sola sesión; entrar con otra cuenta cierra la anterior.

```bash
# Alta desde el administrador. Pide un segundo factor de los últimos 15 minutos.
curl -s "$API/api/admin/users" -H "Authorization: Bearer $TOKEN" -H 'Content-Type: application/json' \
  -d "{\"operationId\":\"$(uuidgen)\",\"username\":\"otra@example.test\",\"displayName\":\"Otra persona\",\"role\":\"Cashier\",\"temporaryPassword\":\"Temporal ficticia 2468\"}"

# El cajero no administra: 403
TOKEN=$(node tools/supabase/demo.mjs login "$DEMO" cashier)
curl -s -o /dev/null -w '%{http_code}\n' "$API/api/admin/users" -H "Authorization: Bearer $TOKEN"
```

El aislamiento entre negocios se comprueba con dos semillas o con `bash scripts/supabase-local.sh test "FullyQualifiedName~IsolationTests"`.

## Trabajar sin conexión y ver pendientes

1. Con la caja abierta y sesión iniciada, detener la autoridad con Ctrl+C.
2. Registrar una venta por la API local (ejemplo en el [README](../README.md#unidades-y-venta)). Se confirma igual.
3. Consultar `GET /api/sync/status`: `state` `Offline`, `pendingCount` mayor que cero y `errorCode` `authority_unavailable`.
4. Volver a iniciar la autoridad. `pendingCount` baja a cero sin intervención; la espera entre reintentos llega como máximo a un minuto.

Lo recibido por la nube se consulta en la base central:

```bash
bash scripts/supabase-local.sh psql -c "SELECT kind, count(*) FROM pos.cloud_events GROUP BY kind"
```

Para ver una conciliación completa: detener la autoridad, vender como cajero, volver a iniciarla con la caja cerrada, dar de baja al cajero desde otra caja y abrir la primera. Las ventas aparecen en `GET /api/admin/reviews`.

La base local está cifrada y no se abre con herramientas externas.

## Fotos

```bash
PRODUCTO=$(curl -s "$API/api/products" -H "Authorization: Bearer $TOKEN" | node -p 'JSON.parse(require("fs").readFileSync(0))[0].id')
curl -s -X PUT "$API/api/admin/products/$PRODUCTO/image?operationId=$(uuidgen)" -H "Authorization: Bearer $TOKEN" \
  -H 'Content-Type: image/jpeg' --data-binary @foto.jpg
curl -s "$API/api/admin/images/status" -H "Authorization: Bearer $TOKEN"
curl -s "$API/api/products/$PRODUCTO/image" -H "Authorization: Bearer $TOKEN" -o foto.webp
```

Requiere sesión de administrador en el equipo escritor. Los objetos centrales se listan con `psql -c "SELECT name, metadata->>'size' FROM storage.objects"`.

## Detener y recuperar

`bash scripts/supabase-local.sh stop` detiene los contenedores y conserva los datos; `start` los retoma. Tras reiniciar la Mac hay que ejecutar `start`: ningún contenedor arranca solo.

Conservar juntos los volúmenes `agropecuaria-cm-dev_*` y `.data/supabase/dev/`. Si falta la carpeta, `start` se detiene en lugar de reemplazar datos. Restaurar `stack.env` desde una copia lo resuelve. Si se movió o renombró la carpeta del repositorio, devolverla a su ruta original: los contenedores están etiquetados con ella. Si los datos no importan, eliminar los volúmenes a mano con Docker es una decisión de quien usa el equipo; el script no lo hace.

Una copia del entorno necesita dos partes: PostgreSQL y archivos de Storage. Una exportación de la base no incluye las fotos. Los pendientes de una caja solo existen en su base local y en sus [respaldos](disaster-recovery.md).

## Pruebas

```bash
bash scripts/check.sh                       # sin servicios, incluye compilación WPF
bash scripts/supabase-local.sh --test start
bash scripts/supabase-local.sh test         # integración completa contra Docker
```

Cada prueba de base usa un esquema temporal con nombre aleatorio que borra al terminar. GitHub Actions ejecuta los mismos comandos.

## Por qué no la CLI de Supabase

La CLI oficial publica los puertos de sus contenedores en todas las interfaces de red de la Mac y no ofrece una opción para limitarlos. Aquí se usa un `compose.yaml` propio con imágenes fijadas por digest, puertos en `127.0.0.1` y solo cinco servicios. PostgreSQL 17.12, Auth 2.200.0 y Storage 1.112.34 son las que fija la CLI 3.8.0. Kong 3.9.5 y Mailpit 1.35.1 son más nuevas, porque las de la CLI tienen [vulnerabilidades corregidas después](audits/sprint-01.2.md#imágenes-docker). No se levantan Studio, Realtime, Edge Functions, PostgREST ni analítica porque el proyecto no los usa.

Diferencias con el servicio alojado que esta copia no demuestra: TLS y red, límites y correo reales, rotación administrada de claves, Supavisor, copias y recuperación puntual, y rendimiento.
