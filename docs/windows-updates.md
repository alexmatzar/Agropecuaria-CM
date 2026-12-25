# Mantenimiento del backend Windows

Solo Staging y datos ficticios. La cuenta virtual atiende la caja. El administrador del equipo instala paquetes y gestiona la confianza. El rol Admin del POS no concede privilegios de Windows. No hay un endpoint HTTP para instalar binarios, emitir certificados o cambiar permisos.

## Antes de actualizar

- Elegir una ventana de mantenimiento. Cerrar las pantallas que escriben datos. Comprobar que los cobros externos tengan recibo y guardar el último folio y el recuento de pendientes. La cola puede tener ventas sin enviar. Una restauración de equipo sin terminar sí impide crear la copia previa.
- Guardar y probar un [respaldo separado de la PC](disaster-recovery.md). Custodiar aparte la clave externa. Tener espacio para ambos instaladores, el respaldo completo, la instalación temporal y los registros de diagnóstico.
- Este procedimiento admite versiones con el mismo esquema SQLite, hoy v10. Un cambio de esquema exige una migración separada, ensayada con copia y conciliación. Si faltan archivos, cambia la identidad o el esquema es incompatible, el servicio no crea una base nueva.
- El MSI de ensayo que construye GitHub Actions no lleva firma comercial. No se acepta para el canal firmado. Tampoco reutilizar una instalación 0.2.6 como si ya tuviera editor fijado. Conservar su instalación y sus datos hasta preparar la incorporación desde una distribución autenticada.

## Canal de actualización firmado

El responsable de publicación construye el MSI en Windows con el certificado de firma de código de su almacén personal y SignTool del SDK. El parámetro selecciona la huella del certificado de firma. La huella SHA-256 que autoriza el editor en el equipo se distribuye por un canal independiente. El certificado TLS local tiene otra finalidad. Nunca usar el certificado efímero de las pruebas para una distribución.

```powershell
./scripts/build-windows-service.ps1 -PackageVersion 0.2.8 -SigningThumbprint $certificadoDeFirma.Thumbprint
```

Antes de instalar el primer paquete, verificar firma, huella SHA-256 del editor y procedencia fuera del POS. Tras la [instalación y el aprovisionamiento](windows-service.md), registrar una vez el mismo MSI firmado y la huella autorizada de 64 dígitos hexadecimales. Usar PowerShell x64 elevado.

```powershell
$bin = Join-Path $env:ProgramFiles 'Agropecuaria CM Backend'
& (Join-Path $bin 'Update-Backend.ps1') -RegisterPackage $msiInicial -PublisherSha256 $huellaAutorizada
```

El registro contrasta el código del producto instalado y la versión activa. Conserva el paquete y los scripts de recuperación en el directorio restringido a Administradores y SYSTEM. Rechaza volver a registrar el editor. La sustitución de un certificado de firma requiere un procedimiento administrativo separado.

Para una versión posterior ya descargada, usar el actualizador en custodia. No ejecutar el MSI con doble clic para reemplazar una instalación.

```powershell
$actualizador = Join-Path $env:ProgramData 'AgropecuariaCM\updates\Update-Backend.ps1'
& $actualizador -Package $msiNuevo
```

1. El actualizador toma un bloqueo común con la renovación TLS. Antes de detener la caja copia el MSI a un archivo privado nuevo y exige firma Authenticode válida, editor fijado, familia de producto correcta, código de producto nuevo y versión superior. Vuelve a comprobar el paquete y su hash justo antes de ejecutarlo.
2. Activa el bloqueo de mantenimiento y detiene el servicio. Lee la base cifrada en una transacción que incluye los cambios confirmados en WAL. Comprueba integridad, claves foráneas, identidad y versión. Registra una huella de los datos, ventas, pendientes, configuración y sobre de clave. Crea además una copia de recuperación cifrada. El diario persistente se actualiza antes de invocar Windows Installer.
3. El candidato inicia en modo de comprobación. Solo responde a `/health` y devuelve 503 a las operaciones de caja. No inicia transferencias, revalidaciones ni rotación de copias. Se comprueban la cuenta, la ruta, HTTPS, la versión que arrancó y el estado completo de los datos.
4. Si todo coincide, se confirma la versión en el diario y se libera el servicio. Si falla antes de confirmar, se intenta volver a los binarios anteriores y se repiten las comprobaciones. La base activa nunca se reemplaza desde una copia antigua. Una diferencia de datos impide reabrir automáticamente la caja.
5. Revisar `LocalReady`, el último recibo, caja, inventario y estados de sincronización. Con red disponible, las confirmaciones posteriores a la reapertura pueden reducir el recuento de pendientes.

## Interrupciones y diagnóstico

Si hubo un reinicio, se requirió reiniciar Windows o se interrumpió la instalación, esperar a que Windows Installer termine. En PowerShell x64 elevado ejecutar el recuperador protegido.

```powershell
$actualizador = Join-Path $env:ProgramData 'AgropecuariaCM\updates\Update-Backend.ps1'
& $actualizador -Recover
```

El diario identifica la última versión confirmada. Si se interrumpió después de confirmarla, se valida esa versión. Si la actualización no había terminado, se intenta reinstalar la anterior. La operación de recuperación requiere el bloqueo de mantenimiento. Si no se puede validar la firma, falta un paquete, hay inconsistencias o falla el arranque, conservar archivos y revisar los registros en `%ProgramData%\AgropecuariaCM\updates` y el visor de eventos. No borrar el marcador ni la cola, ni cambiar la identidad, ni volver a registrar cobros manualmente para desbloquear el equipo.

Las copias previas, paquetes y registros de esta carpeta tienen custodia administrativa independiente de las copias periódicas. Controlar espacio y archivar solo versiones retiradas tras revisar el diario. No retirar los paquetes de la versión confirmada o en curso. Un fallo físico del disco exige recuperación externa.

## Renovación de HTTPS

El aprovisionamiento registra la tarea diaria `AgropecuariaCM-RenewLocalTLS` a las 03:17 locales como SYSTEM, con ejecución al recuperar una oportunidad perdida. Cuando quedan 30 días o menos, crea un certificado local nuevo, restringe la clave y agrega su parte pública a la confianza local. Cambia la configuración de forma atómica y comprueba un nuevo saludo TLS con la huella esperada. El servicio en ejecución selecciona la nueva clave sin reiniciar. Si falla la comprobación, se intenta restablecer la configuración previa. Solo después del éxito se retira la confianza y la clave anterior.

```powershell
Get-ScheduledTaskInfo -TaskName 'AgropecuariaCM-RenewLocalTLS'
& "$env:ProgramFiles\Agropecuaria CM Backend\Renew-ServiceCertificate.ps1" -Force
```

Revisar cualquier resultado distinto de cero. Un equipo apagado durante toda la ventana puede requerir renovación manual. Si se retira definitivamente el producto, desregistrar la tarea como administrador después de custodiar los datos. No quitarla entre versiones.

## Límites de validación

En Windows desechable se usan dos versiones de pruebas y un certificado efímero. Se simula una interrupción con el marcador activo y un MSI firmado que informa una versión incorrecta. La prueba compara los datos de una venta sin conexión tras recuperar y tras actualizar. Siguen pendientes el certificado comercial, sellado de tiempo, rotación del editor, ensayos de apagado físico y la aceptación en la laptop Windows 10/11. Production permanece bloqueado.

Referencias de [firma Authenticode](https://learn.microsoft.com/en-us/powershell/module/microsoft.powershell.security/get-authenticodesignature) y [reversión de Windows Installer](https://learn.microsoft.com/en-us/windows/win32/msi/rollback-installation).
