# IDs de organización

Cada organización tiene un `tenant_id`. Ese número es lo que viaja en el token, lo que usa RLS para filtrar y lo que identifica a la organización en el catálogo, los flags, los reportes y los logs. Por eso tiene una regla:

> **Un `tenant_id` identifica a una sola organización, en cualquier nivel y en cualquier despliegue.**

## Por qué importa

- En una misma base, dos organizaciones con el mismo id se ven los datos entre sí: para RLS son la misma.
- Entre celdas distintas los datos no se mezclan (son bases separadas), pero se cruzan los flags (que van por `(flag, tenant_id)`), la facturación, los reportes y el soporte.
- Mover una organización de un nivel a otro es parte del producto. Si el id estuviera ocupado en el destino, habría que renumerarla y cambiar tokens, llaves y datos.

## Cómo se garantiza

**Todos los ids salen de una sola secuencia, en el catálogo central** (`catalog.tenant_id_seq`). Nadie más genera ids: ni la base de negocio, ni el despliegue de un cliente.

```
                       catalog.tenant_id_seq  (una sola)
                                 │
        ┌────────────────────────┼─────────────────────────┐
   Niveles 1 y 2             Nivel 3                    Nivel 4
   next_tenant_id()     POST /catalog/tenant-ids     reserva (lease) en la base
   (llamada local)       (un id por alta)            del cliente: sec.tenant_id_pool
                                                     (se renueva sola)
```

| Dónde se crea la organización | Modo (`MultiTenancy:IdAllocator:Mode`) | De dónde sale el id |
| --- | --- | --- |
| Niveles 1 y 2 | `CatalogSequence` | `catalog.next_tenant_id()`, en la base de catálogo del mismo despliegue |
| Nivel 3 | `CentralApi` | `POST /catalog/tenant-ids?count=1` a la central |
| Nivel 4 | `LocalPool` | El siguiente id de la reserva local (`sec.take_tenant_id()`). No llama a nadie al crear |

Quien crea la organización pide el id a `ITenantIdAllocator` y lo **inserta explícito**. En el producto hay un solo lugar donde se crean organizaciones, así que el cambio vive ahí.

```csharp
// Program.cs
builder.Services.AddMultiTenancy(builder.Configuration);
builder.Services.AddTenantIdAllocation(builder.Configuration);   // según IdAllocator:Mode

// donde se crea una organización
var id = await allocator.NextAsync(ct);
var organizacion = new Organizacion { Id = id, /* ... */ };
```

La columna del id debe quedar **sin identity** (`alter table ... alter column ... drop identity`; en EF Core, `ValueGeneratedNever()`): así un insert que se salte el allocator **falla** por id nulo, en lugar de crear un id repetido. No sirve `GENERATED ALWAYS`: EF Core no puede insertar un valor explícito en esa columna.

## El nivel 4: reservas

El cliente de nivel 4 se registra y crea sus organizaciones solo, sin llamar a la central en cada alta. Para eso la central le **presta ids por adelantado**:

1. Yalo registra la celda y le presta un paquete de ids: `select catalog.lease_tenant_ids('grupo_comidas', 1000);`. Quedan anotados en `catalog.tenant_id_leases` como de esa celda: ninguna otra celda puede usarlos.
2. Los ids se cargan en la base del cliente (`sec.add_tenant_ids`). Ahí viven en `sec.tenant_id_pool`.
3. Cada alta toma el siguiente id libre. Dos altas a la vez nunca reciben el mismo.
4. Cuando quedan pocos (por defecto, menos del 20% del paquete), `TenantIdPoolRefillService` pide otro a la central (`POST /catalog/tenant-ids?count=1000`) y lo carga. Si la central no responde, solo escribe un log; el despliegue sigue con lo que queda.
5. Si el paquete se agota, **solo falla crear organizaciones nuevas** (`TenantIdPoolExhaustedException`). Todo lo demás sigue funcionando.
6. El health check `tenant-id-pool` (etiqueta `ids`) avisa con `Degraded` cuando el paquete está bajo o vacío. No tiene la etiqueta `ready`: un paquete vacío no debe sacar la instancia de rotación.

Opciones (`MultiTenancy:IdAllocator`):

| Opción | Valor por defecto | Para qué |
| --- | --- | --- |
| `Mode` | `CatalogSequence` | De dónde salen los ids |
| `CatalogAllocatorConnectionName` | `CatalogAllocator` | Cadena de conexión con el rol `catalog_allocator` (modo `CatalogSequence` y lado central) |
| `PoolConnectionName` | `BusinessPool` | Base de negocio que guarda la reserva (modo `LocalPool`) |
| `LeaseSize` | 1000 | Cuántos ids se piden en cada renovación |
| `LowStockPercent` | 20 | Se renueva cuando quedan menos de este porcentaje de `LeaseSize` |
| `RefillIntervalMinutes` | 30 | Cada cuánto se revisa la reserva |
| `MaxLeaseSize` | 10000 | Máximo que entrega el endpoint central en una llamada |

## Lado central

```csharp
builder.Services.AddTenantIdLeaseIssuer(builder.Configuration);   // usa ConnectionStrings:CatalogAllocator
app.MapTenantIdLeases();                                          // POST /catalog/tenant-ids?count=n
```

- El endpoint exige una **credencial de despliegue**: claim `cell_id`, scope `catalog:allocate` y ningún `tenant_id`. La celda sale del token, nunca de la URL: un despliegue solo puede pedir ids para sí mismo.
- El rol `catalog_allocator` no puede leer ni cambiar nada del catálogo. Solo ejecuta `next_tenant_id` y `lease_tenant_ids`, que son `SECURITY DEFINER` con el `search_path` fijado.
- Cada paquete queda en la auditoría del catálogo.

## Mover una organización

El id **no cambia**. En la central solo se actualiza a qué base (y por tanto a qué celda) pertenece. El trigger `check_tenant_id_range` solo rechaza un id reservado o prestado a otra celda; una celda puede tener cualquier otro id, así que la organización que llega conserva el suyo. Cuando el catálogo viene de la central (`CentralApi`), la librería no valida rangos.

## Ids que ya existen

No se renumera nada. La secuencia arranca por encima del mayor id en uso (en `004_tenant_id_allocation.sql`, `start 10000`: **súbelo** según el máximo real de producción más un margen). `next_tenant_id()` además salta cualquier id que ya sea una organización, esté en un rango reservado a mano o esté prestado.

Los rangos de `catalog.tenant_id_ranges` y `MultiTenancy:TenantIdRange` siguen existiendo para bloques reservados a mano antes de este diseño. Son opcionales y ya no son la forma de obtener un id.

## Qué no se puede garantizar, y cómo se cubre

En el nivel 4 la base es del cliente y Yalo no la ve. Alguien con acceso total podría insertar a mano una organización con un id ya usado. No hay forma técnica de impedirlo desde fuera. La garantía es:

- **Al emitir:** todo id válido sale del catálogo y queda registrado a su celda.
- **Al cruzar hacia Yalo:** cuando una organización de nivel 4 entra a Yalo (migración, facturación, reportes), la central debe validar su id contra el catálogo antes de aceptarla; si choca, se rechaza o se renumera en ese momento.
- **Al renovar la reserva** (si hay conexión), el despliegue puede informar los ids que usó y la central alertar de los que no vinieron de su reserva. Esta parte aún no está implementada.

El impacto de un id repetido dentro del despliegue del cliente queda en ese despliegue: la central nunca confía en sus tokens, así que no abre datos de otras organizaciones.

## Archivos

| Archivo | Qué hay |
| --- | --- |
| `db/catalog/004_tenant_id_allocation.sql` | Secuencia, `next_tenant_id`, `tenant_id_leases`, `lease_tenant_ids`, rol `catalog_allocator` |
| `db/business/004_tenant_id_pool.sql` | `sec.tenant_id_pool`, `add_tenant_ids`, `take_tenant_id`, `tenant_id_pool_remaining` |
| `src/MultiTenancy/Ids/TenantIdAllocation.cs` | `ITenantIdAllocator` y sus tres implementaciones, renovación y health check |
| `db/tests/catalog_allocation.sql`, `db/tests/business_id_pool.sql` | Pruebas SQL (corren con `db/tests/run.sh`) |

Guías por nivel: [docs/implementation](implementation/README.md).
