# Servicio e instalador Windows: Staging

Esta etapa prepara solo el backend. La integración con [Supabase](cloud-supabase.md) está implementada y probada en local; falta un proyecto alojado con HTTPS al cual conectar el servicio. No inicia sesión con cuentas locales ni activa Production. No usar aún datos del cliente. El MSI x64 incluye .NET y registra un servicio de arranque manual hasta completar el aprovisionamiento; no necesita Visual Studio, SDK ni PostgreSQL en la PC.

## Construir y validar

Con el SDK que fija `global.json`, en PowerShell 7 sobre Windows, desde la raíz del repositorio:

```powershell
./scripts/build-windows-service.ps1
```

Genera en `.artifacts/service/` un MSI con [nombre único por compilación](versioning.md#identificar-una-compilación) y su SHA256. Rechaza cualquier paquete NuGet cuyo contenido no coincida con los `packages.lock.json`. Instala WiX CLI 4.0.6 en `.cache/wix4`, nunca globalmente. El MSI de Staging usa ProductVersion 0.2.8 (tres componentes comparables por Windows Installer); la versión comercial futura 2.x puede actualizarlo. El MSI tiene identidad de actualización estable, rechaza downgrade y detiene el servicio al quitar/reemplazar binarios. No incluye WPF ni secretos. GitHub Actions construye el mismo MSI, registra su SHA-256 en el resumen de la ejecución y lo ofrece como `windows-service-msi` solo si la variable `UPLOAD_ARTIFACTS` del repositorio vale `true`.

Solo en un runner/VM Windows desechable y con PowerShell elevado:

```powershell
./scripts/test-windows-service.ps1
```

El ensayo instala el MSI, verifica cuenta, TLS, ACL, recuperación de claves, renovación en caliente y el ciclo de [actualización con ventas pendientes](windows-updates.md). Los certificados de firma de prueba solo existen en el equipo desechable. El MSI de ensayo queda sin firma comercial.

## Primera instalación de prueba

1. Instalar el MSI con permisos administrativos. El servicio se registra como `Agropecuaria.LocalApi` bajo `NT SERVICE\Agropecuaria.LocalApi`, sin contraseña almacenada. Permanece detenido.
2. Abrir PowerShell como administrador. Elegir una carpeta de recuperación protegida (idealmente un medio externo seguro). El archivo de destino debe ser nuevo. Con identificadores ficticios para esta prueba:

```powershell
& "$env:ProgramFiles\Agropecuaria CM Backend\Provision-Service.ps1" `
  -TenantId ([Guid]::NewGuid()) -StoreId ([Guid]::NewGuid()) `
  -RecoveryPath 'E:\Custodia\agropecuaria-recovery.key'
Invoke-RestMethod https://127.0.0.1:5187/health
```

El aprovisionamiento requiere que ProgramData/AgropecuariaCM no exista; nunca adopta o sobrescribe datos anteriores. Para un negocio real los identificadores deben venir de la autoridad central: no inventarlos ni cambiar la identidad de una SQLite existente. Sin una autoridad alojada, la instalación demuestra infraestructura y aislamiento, no ventas con usuarios reales. Cuando exista, un administrador edita `service.json` y reinicia el servicio. `Supabase` es una sección nueva; `Identity` y `Sync` ya existen y se **reemplazan**, porque una sección repetida impide el arranque. `Installation` y `LocalApi` no se tocan. La clave es la **publicable**. Este ejemplo no se ha ejecutado en Windows:

```json
"Supabase": { "Url": "https://PROYECTO.supabase.co/", "PublishableKey": "sb_publishable_…" },
"Identity": { "Mode": "Supabase", "AuthorityEndpoint": "https://autoridad.example/" },
"Sync": { "Enabled": true, "Mode": "Cloud" }
```

El script crea un certificado TLS RSA no exportable, válido un año, restringido a servidor y SAN localhost/127.0.0.1. Confía solamente en su parte pública mediante el almacén Root de la máquina y concede lectura de la clave privada a la cuenta virtual. Kestrel escucha exclusivamente 127.0.0.1:5187 con TLS 1.2/1.3; no abre el firewall ni escucha en LAN. La [tarea de renovación y el actualizador](windows-updates.md) comparten un bloqueo de mantenimiento. El certificado se reemplaza durante los últimos 30 días de vigencia.

La configuración administrativa `service.json` vive en ProgramData/AgropecuariaCM. Solo Administrators y SYSTEM pueden modificarla; el servicio puede leerla. La subcarpeta `.data` permite modificación únicamente a esos administradores y a la cuenta del servicio. Usuarios ordinarios no tienen acceso a base, WAL ni sobres. Los binarios conservan las protecciones de Program Files.

DPAPI LocalMachine permite descifrar a cualquier proceso que obtenga el sobre: la ACL privada es parte indispensable de esta protección. No protege frente a un administrador comprometido. No se entrega la clave a WPF. El aprovisionamiento administrativo crea la base y el sobre una sola vez. La cuenta del servicio solo puede leer el sobre y la configuración. En cada arranque comprueba identidad, permisos, esquema y archivos existentes.

Antes de arrancar el servicio, el script exporta la clave de recuperación con DACL Administrators/SYSTEM, creación exclusiva y comparación SHA256 antes de eliminar la copia temporal de ProgramData. Después habilita arranque automático, reinicios con espera ante caída del proceso y la tarea de renovación. Es necesario custodiar esa clave fuera de la PC y separada de los respaldos. Ver [política y recuperación en otra PC](disaster-recovery.md).

## Fallos y recuperación

El aprovisionamiento falla conservando el estado para diagnóstico; detiene el servicio si la verificación no termina. No reejecutar borrando datos. Si ya arrancó y solo falló la exportación, ejecutar como administrador:

```powershell
& "$env:ProgramFiles\Agropecuaria CM Backend\Export-Recovery.ps1" -Destination 'E:\Custodia\otro-archivo-nuevo.key'
```

Si falló el aprovisionamiento, revisar el estado sin recrear la instalación. Si falta el sobre, recuperar la clave con el servicio detenido y conservar todos los originales. El MSI incluye la herramienta de recuperación. Ejecutar como administrador hacia un archivo nuevo y revisar su propietario y permisos antes de adoptarlo.

```powershell
& "$env:ProgramFiles\Agropecuaria CM Backend\security\Agropecuaria.Security.Cli.exe" recover `
  'E:\Backup\recovery-envelope.json' 'E:\Custodia\agropecuaria-recovery.key' `
  'C:\ProgramData\AgropecuariaCM\.data\security\recovered-keyring.json' --windows-machine-dpapi
```

El comando anterior recupera únicamente el sobre para la misma base. Mantener intactos los originales, la identidad y los permisos. Para pasar a otra PC usar [verify-backup y stage-restore](disaster-recovery.md) con la clave externa. El equipo de reemplazo tendrá su propia clave y su propio identificador.

Diagnóstico: visor de eventos Application/Service Control Manager y `Get-Service Agropecuaria.LocalApi`. Para instalar/desinstalar con log: `msiexec /i <ruta.msi> /l*v <ruta.log>` y `msiexec /x <ruta.msi> /l*v <ruta.log>`. La desinstalación detiene/elimina el servicio y sus binarios; conserva ProgramData, claves y certificados. No se eliminan automáticamente recursos de confianza que pueden hacer falta al reinstalar. Tras retirar definitivamente la instalación, un administrador debe retirar de My y Root solo el certificado cuyo thumbprint figura en service.json, después de custodiar datos y recuperación.

## Pendientes antes de producción

Se requieren una identidad de publicación real, sellado de tiempo, ensayos de cortes físicos, aceptación en Windows limpio, autoridad HTTPS y Supabase reales y pruebas operativas de recuperación. Production permanece bloqueado.

Referencias: [servicios .NET](https://learn.microsoft.com/dotnet/core/extensions/windows-service), [cuentas de servicio](https://learn.microsoft.com/windows/win32/services/service-user-accounts), [alcances DPAPI](https://learn.microsoft.com/dotnet/api/system.security.cryptography.dataprotectionscope), [ServiceInstall de WiX](https://docs.firegiant.com/wix/schema/wxs/serviceinstall/).
