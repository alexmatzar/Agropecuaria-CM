# Servicio e instalador Windows: Staging

Esta etapa prepara solo el backend. Firebase real continúa pendiente. No inicia sesión con cuentas locales ni activa Production. No usar aún datos del cliente. El MSI x64 incluye .NET y registra un servicio de arranque manual hasta completar el aprovisionamiento; no necesita Visual Studio, SDK ni PostgreSQL en la PC.

## Construir y validar

Con el SDK .NET 10.0.405 o un parche posterior, en PowerShell 7 sobre Windows, desde la raíz del repositorio:

```powershell
./scripts/build-windows-service.ps1
```

Genera `.artifacts/service/Agropecuaria-CM-Backend-Staging-x64.msi` y su SHA256. Instala WiX CLI 4.0.6 en `.cache/wix4`, nunca globalmente. El MSI de Staging usa ProductVersion 0.2.3 (tres componentes comparables por Windows Installer); la versión comercial futura 2.x puede actualizarlo. El MSI tiene identidad de actualización estable, rechaza downgrade y detiene el servicio al quitar/reemplazar binarios. No incluye WPF ni secretos. El artefacto `windows-service-msi` de GitHub Actions contiene este resultado.

Solo en un runner/VM Windows desechable y con PowerShell elevado:

```powershell
./scripts/test-windows-service.ps1
```

Instala mediante msiexec, aprovisiona datos ficticios, verifica identidad virtual real, HTTPS con validación normal del certificado, rechazo 401 sin sesión, rechazo de HTTP, ACL cerrada, SQLite inicializada por el servicio, exportación de recuperación, reinicio con la misma clave y desinstalación conservando datos. No valida todavía una actualización entre dos versiones publicadas ni un corte de energía durante instalación. El runner no sustituye aceptación en la laptop del negocio.

## Primera instalación de prueba

1. Instalar el MSI con permisos administrativos. El servicio se registra como `Agropecuaria.LocalApi` bajo `NT SERVICE\Agropecuaria.LocalApi`, sin contraseña almacenada. Permanece detenido.
2. Abrir PowerShell como administrador. Elegir una carpeta de recuperación protegida (idealmente un medio externo seguro). El archivo de destino debe ser nuevo. Con identificadores ficticios para esta prueba:

```powershell
& "$env:ProgramFiles\Agropecuaria CM Backend\Provision-Service.ps1" `
  -TenantId ([Guid]::NewGuid()) -StoreId ([Guid]::NewGuid()) `
  -RecoveryPath 'E:\Custodia\agropecuaria-recovery.key'
Invoke-RestMethod https://127.0.0.1:5187/health
```

El aprovisionamiento requiere que ProgramData/AgropecuariaCM no exista; nunca adopta o sobrescribe datos anteriores. Para un negocio real los identificadores deben venir de la autoridad central: no inventarlos ni cambiar la identidad de una SQLite existente. Mientras Firebase siga pendiente, la instalación demuestra infraestructura y aislamiento, no ventas con usuarios reales.

El script crea un certificado TLS RSA no exportable, válido un año, restringido a servidor y SAN localhost/127.0.0.1. Confía solamente en su parte pública mediante el almacén Root de la máquina y concede lectura de la clave privada a la cuenta virtual. Kestrel escucha exclusivamente 127.0.0.1:5187 con TLS 1.2/1.3; no abre el firewall ni escucha en LAN. Su certificado debe renovarse antes de caducar; un certificado caducado impide arrancar. La renovación automatizada sigue pendiente.

La configuración administrativa `service.json` vive en ProgramData/AgropecuariaCM. Solo Administrators y SYSTEM pueden modificarla; el servicio puede leerla. La subcarpeta `.data` permite modificación únicamente a esos administradores y a la cuenta del servicio. Usuarios ordinarios no tienen acceso a base, WAL ni sobres. Los binarios conservan las protecciones de Program Files.

DPAPI LocalMachine permite descifrar a cualquier proceso que obtenga el sobre: la ACL privada es parte indispensable de esta protección. No protege frente a un administrador comprometido. No se entrega la clave a WPF. El servicio crea su SQLite cifrada durante el primer arranque; un archivo de base existente sin sobre causa fallo en vez de crear una clave nueva.

Tras arrancar y verificar HTTPS, el script exporta la clave de recuperación con DACL Administrators/SYSTEM, creación exclusiva y comparación SHA256 antes de eliminar la copia temporal de ProgramData. Después habilita arranque automático y reinicios con espera ante caída del proceso. Es necesario custodiar esa clave fuera de la PC junto con backups y su sobre de recuperación; la sincronización no reemplaza un backup.

## Fallos y recuperación

El aprovisionamiento falla conservando el estado para diagnóstico; detiene el servicio si la verificación no termina. No reejecutar borrando datos. Si ya arrancó y solo falló la exportación, ejecutar como administrador:

```powershell
& "$env:ProgramFiles\Agropecuaria CM Backend\Export-Recovery.ps1" -Destination 'E:\Custodia\otro-archivo-nuevo.key'
```

Revisar después HTTPS y habilitar `Set-Service Agropecuaria.LocalApi -StartupType Automatic`. Si existe base pero falta el sobre, restaurar por el procedimiento de backup/recuperación con Security.Cli, manteniendo originales. El MSI incluye `security/Agropecuaria.Security.Cli.exe`. Con el servicio detenido, recuperar a un archivo nuevo (nunca sobre el sobre original), en PowerShell elevado:

```powershell
& "$env:ProgramFiles\Agropecuaria CM Backend\security\Agropecuaria.Security.Cli.exe" recover `
  'E:\Backup\recovery-envelope.json' 'E:\Custodia\agropecuaria-recovery.key' `
  'C:\ProgramData\AgropecuariaCM\.data\security\recovered-keyring.json' --windows-machine-dpapi
```

La adopción de la copia restaurada y el sobre exige conservar identidad de instalación, ACL y originales; no renombrarlos mientras el servicio esté activo. La conciliación de ventas aún no enviadas sigue siendo otro criterio pendiente. La recuperación de una máquina perdida exige clave externa y backup; DPAPI de esa máquina no es portable.

Diagnóstico: visor de eventos Application/Service Control Manager y `Get-Service Agropecuaria.LocalApi`. Para instalar/desinstalar con log: `msiexec /i <ruta.msi> /l*v <ruta.log>` y `msiexec /x <ruta.msi> /l*v <ruta.log>`. La desinstalación detiene/elimina el servicio y sus binarios; conserva ProgramData, claves y certificados. No se eliminan automáticamente recursos de confianza que pueden hacer falta al reinstalar. Tras retirar definitivamente la instalación, un administrador debe retirar de My y Root solo el certificado cuyo thumbprint figura en service.json, después de custodiar datos y recuperación.

## Pendientes antes de producción

Firma del MSI y ejecutables; renovación de certificado; actualización/rollback con dos versiones y fallos de energía; aceptación Windows limpio; conectar autoridad/Firebase reales; gestión de respaldo y restauración operativa. Production permanece bloqueado. Esta etapa no completa compras, caja, imágenes ni los demás criterios del backend MVP.

Referencias: [servicios .NET](https://learn.microsoft.com/dotnet/core/extensions/windows-service), [cuentas de servicio](https://learn.microsoft.com/windows/win32/services/service-user-accounts), [alcances DPAPI](https://learn.microsoft.com/dotnet/api/system.security.cryptography.dataprotectionscope), [ServiceInstall de WiX](https://docs.firegiant.com/wix/schema/wxs/serviceinstall/).
