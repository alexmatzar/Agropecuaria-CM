# Límites de solicitudes

Protegen la **disponibilidad** de Cloud.Api y del servicio local. Ninguna regla sobre dinero, permisos o duplicados depende de ellos.

## Qué protege cada límite

La caja habla con dos servicios distintos:

| Flujo | Pasa por | Quién limita |
|---|---|---|
| Entrar, renovar, segundo factor, código de correo | Supabase Auth, directamente | **Supabase Auth**, por IP y por cuenta para los correos. Cloud.Api no ve esas solicitudes |
| Autorizar sesión, sincronizar, fotos, conciliar, administrar | Cloud.Api | Esta página |
| Pantallas de la caja | Servicio local, solo loopback | 20 intentos por minuto en las rutas de credenciales |

Un atacante con la clave publicable puede dirigirse a Supabase Auth sin tocar Cloud.Api. Los límites del proveedor se revisan en su configuración antes de un piloto remoto.

## Cloud.Api

Dos etapas, con los limitadores oficiales de .NET (`System.Threading.RateLimiting`).

**Antes de autenticar**, porque comprobar un token cuesta una consulta al proveedor y otra a la base:

| Límite | Valor | Partición |
|---|---:|---|
| Solicitudes por segundo | 100, con ráfaga de 1 000 | IP. En IPv6, el bloque /64 |
| Solicitudes en curso o en espera | 512 | Todo el proceso |

**Después de autenticar:**

| Límite | Valor | Partición |
|---|---:|---|
| Simultáneas por negocio | 16 y 48 en espera | Negocio de la credencial del dispositivo o de la persona |
| Simultáneas sin negocio | 4 y 8 en espera | Persona |
| Simultáneas en total | 48 y 256 en espera | Todo el proceso |
| Sincronización | 50 por segundo, ráfaga de 1 000 | Dispositivo |
| Fotos | 600 por minuto | Dispositivo |
| Consultas administrativas | 300 por minuto | Persona |
| Sesiones | 60 por minuto | Persona |
| Decisiones de conciliación | 60 por minuto | Persona |
| Usuarios y dispositivos | 60 por minuto | Persona |
| Contraseñas y segundo factor | 30 por minuto | Persona |

Además: cuerpo máximo de 768 KB en el centro y 256 KB en la caja, y 60 segundos por solicitud (`504`). La cancelación del cliente libera su lugar.

Los números salen de lo medido: una caja que vacía una cola larga usa unas 25 solicitudes por segundo y una en reposo, una por minuto. Se ajustan en `Cloud:Limits`.

### Por qué un negocio no puede ocupar todo

El turno del negocio se pide **antes** que el del proceso. Quien espera su turno propio no ocupa lugares comunes. El negocio sale de la credencial verificada: escribir otro `TenantId` en la ruta no gasta el cupo ajeno.

### Dirección IP y proxy

`X-Forwarded-For` se ignora: cualquiera puede escribirlo. Detrás de un balanceador hay que nombrar su IP en `Cloud:TrustedProxies`; si no, todas las tiendas compartirían una sola partición.

### Memoria

Las particiones inactivas las descarta .NET. Solo existen para IP que llegaron de verdad, dispositivos registrados y personas autenticadas.

## La respuesta

`429` con `Retry-After` y `code: rate_limited`. La caja lo trata como una espera:

- no cierra la sesión ni cuenta como revocación;
- no pierde ni descarta ventas, y se sigue vendiendo;
- espera lo pedido y continúa en orden. Si el ciclo avanzó, la espera no crece.

El servidor escribe como mucho una línea de aviso por segundo, con ruta, negocio, solicitante y cuántos rechazos se omitieron. No incluye cuerpos, tokens ni correos.

## Varias réplicas

El conteo vive en la memoria de cada proceso:

- con *N* réplicas, el límite efectivo se multiplica hasta por *N*;
- un reinicio empieza de cero;
- no sirve como protección contra un ataque distribuido, que corresponde al borde de la red.

No se añadió Redis: hoy hay un solo proceso y nada de lo que importa conservar depende del conteo. Con varias réplicas habría que dividir los valores o limitar en el balanceador.

## Pruebas

`RateLimitTests`, con procesos reales: ráfaga legítima, abuso, dos negocios a la vez, `Retry-After`, partición y recuperación sin perder la cola. [Entrega con límites estrictos](sync-performance.md#conciliación-y-límites).
