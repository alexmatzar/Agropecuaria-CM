# Presupuesto de nube para el POS

22 de diciembre de 2026 · USD por mes · [Arquitectura y controles](cloud-supabase.md) · [Abrir calculadora en el navegador](cloud-costs.html)

Estimación de gastos internos. El piloto carece de cobros, suscripciones o niveles comerciales. No se ha creado un proyecto ni activado servicios de pago. Los precios se deben revisar antes de contratar.

## Decisión para una tienda

**Laboratorio ahora, US$0 adicionales de nube.** Ejecutar el servicio, Cloud.Api y las pruebas con datos sintéticos en equipo propio. [Supabase local](supabase-local.md) ya está integrado. Este montaje no proporciona un servidor remoto ni una copia independiente por sí mismo.

**Piloto remoto posterior.** [Supabase Free](https://supabase.com/pricing) contempla 500 MB de base de datos, 1 GB de objetos, 5 GB de salida sin caché, 5 GB con caché y 50 000 usuarios activos mensuales. La cuota de fotos es independiente. La inactividad de una semana puede pausar el proyecto. No depender de Free para la recuperación de la tienda. El [correo predeterminado](https://supabase.com/docs/guides/auth/auth-smtp) se limita al equipo del proyecto. Una API .NET accesible desde otra red necesitaría infraestructura propia o alojamiento adicional. Como referencia, una instancia de US$12 más US$5 de reserva y US$0,24 de IA sumarían **US$17,24** si el consumo cabe en Free. Con IA simulada serían US$17. Ninguno de esos servicios se activa ahora.

**Límites para la tienda de prueba.** Se proyectan 65 MB de base al inicio y 21,17 MB adicionales por mes. Al finalizar el mes 12 habría unos 319 MB en PostgreSQL y 102 MB de fotos. A 60 ventas diarias la base cruzaría los 400 MB en el mes 16 y los 500 MB en el 21. A 120 ventas diarias serían los meses 9 y 11. Son referencias de planificación. La [cuota de tamaño de base](https://supabase.com/docs/guides/platform/database-size) y la capacidad física de disco se administran por separado. Medir el tamaño real al cargar el catálogo y cada semana. No borrar ventas ni pendientes para recuperar cuota.

La salida merece atención desde el primer día. Con el patrón de consultas anterior y la PC activa 24/7, la proyección llega a **5,70 GB** en el mes 12. Usando el equipo solo 12 horas por día abierto se estiman 3,29 GB. Con la optimización ya aplicada, 1,54 GB aun encendido 24/7. El valor depende de los bytes por respuesta y las copias. Las [cuotas de salida](https://supabase.com/docs/guides/platform/manage-your-usage/egress) se comparten entre componentes. Los datos que salen del pooler se cuentan una vez en Supabase.

## Operación alojada si se autoriza en el futuro

Cada fila es un escenario independiente con una organización Pro, un proyecto productivo compartido y una API. Las cifras representan el **mes 12**, con doce meses acumulados de historial. En la columna objetivo se supone una consulta por minuto en reposo. La última columna usa el sondeo anterior al Sprint 01 y conserva el mismo tamaño de servidores.

| Negocios | Supabase¹ | API .NET | PITR² | Copias y operación | IA | Total objetivo | Total con el sondeo anterior |
|---:|---:|---:|---:|---:|---:|---:|---:|
| 1 | 25,00 | 12,00 | 0 | 5,00 | 0,24 | **42,24** | 42,24 |
| 10 | 30,00 | 24,00 | 0 | 10,03 | 2,40 | **66,43** | 66,43 |
| 100 | 78,25 | 78,00 | 100 | 25,94 | 24,00 | **306,19** | 333,06 |
| 1 000 | 362,96 | 312,00 | 100 | 109,99 | 240,00 | **1 124,95** | 1 561,37 |

¹ Incluye plan, cómputo neto, disco, fotos, usuarios activos y transferencia. ² Recuperación de PostgreSQL a un instante de los últimos siete días, [complemento de unos US$100 al mes por proyecto](https://supabase.com/docs/guides/platform/manage-your-usage/point-in-time-recovery). Se modela desde 100 negocios por prudencia presupuestaria. El objetivo de recuperación puede exigirlo desde la primera tienda. Las [copias diarias de Pro](https://supabase.com/docs/guides/platform/backups) cubren siete días y dejan fuera los archivos de Storage.

| Negocios | Tickets al mes | Datos acumulados en GB | Disco previsto en GB | WebP en GB | Salida Supabase en GB al mes | PostgreSQL | API |
|---:|---:|---:|---:|---:|---:|---|---|
| 1 | 1 560 | 0,32 | 8 | 0,10 | 1,54 | Micro | 1 compartida de 1 GiB |
| 10 | 15 600 | 2,74 | 8 | 1,02 | 13,47 | Small | 2 compartidas de 1 GiB |
| 100 | 156 000 | 26,95 | 34 | 10,16 | 132,75 | Medium | 2 dedicadas de 1 vCPU y 2 GiB |
| 1 000 | 1 560 000 | 269,08 | 337 | 101,58 | 1 325,59 | XL | 4 dedicadas de 2 vCPU y 4 GiB |

Los tamaños son hipótesis de capacidad. Compartir la base reduce gastos y exige probar aislamiento y saturación. Antes de cambiar de escala, medir el costo de autorización, latencia entre proveedores, conexiones, bloqueos, CPU, IOPS y ancho de banda de restauración. El valor por negocio es un promedio contable. No representa un precio de venta.

## Medición reproducible sobre el código del POS

Se ejecutaron [tres pruebas de capacidad](../tests/Agropecuaria.Tests/PostgresReplicationTests.cs) en PostgreSQL 18.6 local, macOS ARM64, con las migraciones 001–008 y datos ficticios. Cada prueba abre un turno, registra productos, ejecuta 300 ventas en efectivo y envía eventos mediante `CloudReplication.Accept`. Se comprueba el número de ventas y eventos y la ausencia de pendientes locales.

| Líneas por ticket | Ventas | Crecimiento en bytes | Bytes por ticket | KiB por ticket |
|---:|---:|---:|---:|---:|
| 1 | 300 | 1 777 664 | 5 925 | 5,79 |
| 3 | 300 | 2 203 648 | 7 345 | 7,17 |
| 8 | 300 | 3 309 568 | 11 031 | 10,77 |

Se mide la diferencia de `pg_total_relation_size` de tablas ordinarias del esquema temporal, incluidos TOAST e índices, después del catálogo y la apertura. La distribución de páginas varía entre ejecuciones. Se repiten productos y se usa un único turno. Esto no mide la red, WAL, tamaño inicial de Supabase, usuarios reales, devoluciones, concurrencia o rendimiento de los servidores seleccionados. Usamos 12 KiB por venta y una partida adicional para el resto. Reemplazar ambos valores con telemetría del piloto.

Para repetir, con [Supabase de pruebas](supabase-local.md) iniciado. Desde el Sprint 01 la prueba usa PostgreSQL 17.12 y la migración 009; la tabla conserva la medición original.

```bash
dotnet test tests/Agropecuaria.Tests --filter FullyQualifiedName~MeasureSaleFootprint --logger 'console;verbosity=detailed'
node --test scripts/check-cloud-costs.mjs
```

## Supuestos, tarifas y fórmulas

- Una sucursal, una PC encendida 30 días, cuatro usuarios activos y una sesión de 12 horas por día abierto. 60 tickets de tres líneas por día durante 26 días al mes. El mes proyectado es editable. Los meses previos se conservan completos.
- MB y GB decimales. 1 KiB equivale a 1 024 bytes y 1 GiB a 2³⁰ bytes. Para `n` negocios y `m` meses, base en MB = `50 + n × (15 + m × (2 + 60 × 26 × 12 × 1024 / 10⁶))`. Los 50 MB de sistema, 15 MB de catálogo por tienda y 2 MB mensuales de auditoría y otros eventos son provisiones sin medir. Disco previsto = máximo entre 8 GB y el tamaño de la base × 1,25 redondeado hacia arriba. [Se factura disco aprovisionado](https://supabase.com/docs/guides/platform/manage-your-usage/disk-size), sujeto a variaciones por WAL y ampliaciones.
- Cada tienda empieza con 1 000 WebP únicos y conserva 20 más al mes. Cada archivo pesa 80 KiB de media bajo el [límite de 160 KiB](product-images.md). Se lee un 10 % del catálogo cada mes y se incluye una copia externa de los objetos nuevos. El primer mes incluye los originales ya normalizados. Sin deduplicación entre negocios.
- [Supabase Pro](https://supabase.com/pricing) = US$25 + [cómputo aproximado](https://supabase.com/docs/guides/platform/compute-and-disk) de US$10 / 15 / 60 / 210 menos un crédito de US$10 por organización. Excesos mensuales de disco sobre 8 GB a US$0,125/GB, fotos sobre 100 GB a US$0,0213/GB, salida sin caché sobre 250 GB a US$0,09/GB y usuarios sobre 100 000 a US$0,00325. No se descuenta caché, no se prevé Realtime ni Edge Functions. Si el límite de gasto impide excedentes, habrá que ajustar la carga o revisar el presupuesto antes de habilitarlos.
- Sondeo anterior con dos peticiones por ciclo en reposo y 2,5 segundos medios de espera. Sin descontar latencia, 30 × 86 400 × 2 / 2,5 = 2 073 600 peticiones por PC y mes. La consulta por minuto da 43 200 y está implementada; en [180 segundos medidos](sync-performance.md) hubo dos solicitudes de unos 600 bytes HTTP cada una, frente a los 2 KiB que se reservan aquí. Se suma una validación por minuto activo, dos peticiones por evento y una por consulta de IA. Eventos estimados = 115 % de tickets redondeados hacia arriba más diez eventos por tienda y día abierto.
- Salida estimada = 2 KiB por petición + 12 KiB por evento + lecturas de fotos + exportaciones externas. Son asignaciones de tráfico para dimensionar respuestas y sobrecarga de protocolo. Se deben sustituir por bytes reales de Supabase y de la API, especialmente para validación y páginas vacías. La transferencia por HTTP y la de PostgreSQL no son idénticas.
- [DigitalOcean App Platform](https://docs.digitalocean.com/products/app-platform/details/pricing/) como referencia de alojamiento .NET en contenedor Linux. Instancias de US$12, 39 y 78 con 150, 300 y 500 GiB incluidos por instancia. Salida adicional a US$0,02/GiB. Se aproxima la salida de la API por la salida de Supabase más la subida de objetos. Son dos tramos facturables por proveedores diferentes. La capacidad necesaria aún requiere pruebas de carga.
- Copia externa semanal de 30/7 bases al mes, presupuestando cada exportación con el tamaño de fin de mes, y retención de cinco versiones más los objetos únicos. [Backblaze B2](https://www.backblaze.com/cloud-storage/pricing) como referencia, US$6,95/TB por 30 días después de los primeros 10 GB. Reserva aparte de US$5 / 10 / 25 / 100 para correo, monitorización, trabajos de copia y operaciones menores. Es una provisión, pendiente de cotizar. La automatización y las pruebas de restauración del proveedor siguen pendientes.
- Reportes sobre SQL local y proyecciones de nube dentro del cómputo presupuestado. Para IA se modelan 60 consultas mensuales por negocio con 2 000 tokens de entrada y 400 de salida. Como referencia de precio, [Haiku 4.5](https://platform.claude.com/docs/en/about-claude/pricing) a US$1 y US$5 por millón respectivamente. Resultado de US$0,004 por consulta. Laboratorio sin consumo externo. El proveedor de IA queda por decidir.

## Sensibilidad del presupuesto

Con 1 000 negocios, pasar de 30 a 120 ventas diarias mueve el total mensual objetivo de US$1 057 a US$1 264 con los mismos servidores. La mayor incertidumbre es el tráfico. Exportar la base entera cada día en lugar de una vez por semana eleva la proyección a US$1 908. Antes de escalar evaluar exportaciones incrementales con una restauración comprobada. Los 60 mensajes de IA por negocio equivalen a US$240 en ese escenario. Multiplicar por diez el uso añadiría US$2 160.

Cifras sin impuestos, personal, soporte dedicado, licencias, hardware, red privada, firma de código, segunda región, entornos de pago adicionales, restauraciones masivas ni SLA contractual. El respaldo de la PC en un medio externo existente tampoco incluye el costo de adquirir ese medio. No se aprovisionaron recursos. Cualquier contratación requiere una decisión posterior.
