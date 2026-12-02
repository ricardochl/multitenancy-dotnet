# Row-level security (RLS)

RLS es una función de PostgreSQL que filtra **filas** según quién consulta. Se usa como última barrera del aislamiento entre organizaciones: aunque el código se equivoque, la base no devuelve ni deja escribir filas de otra organización.

## Por qué hace falta

La librería ya aísla en dos capas antes de llegar a la base:

1. La organización sale solo del token.
2. El filtro de EF Core agrega `WHERE tenant_id = ...` a cada consulta.

Pero el filtro de EF Core solo cubre lo que pasa por EF Core. **No cubre**:

- SQL a mano, Dapper o Npgsql directo;
- procedimientos almacenados y funciones;
- reportes, BI y scripts de soporte;
- un `IgnoreQueryFilters()` o un `WHERE` olvidado en código nuevo.

RLS cubre todo eso, porque lo aplica la base, no la aplicación. Y **falla cerrado**: si una conexión no trae organización, no devuelve nada.

## Cómo funciona

```mermaid
sequenceDiagram
    participant L as Librería
    participant DB as PostgreSQL
    L->>DB: abre conexión como app_business
    L->>DB: set_config('app.tenant_id', '5617')
    L->>DB: select * from sales
    Note over DB: política tenant_isolation:<br/>tenant_id = sec.current_tenant()
    DB-->>L: solo filas con tenant_id = 5617
    L->>DB: insert into sales (tenant_id = 4100, ...)
    DB-->>L: ERROR: new row violates row-level security policy
```

Las piezas:

| Pieza | Dónde | Qué hace |
| --- | --- | --- |
| `set_config('app.tenant_id', ...)` | La librería, en cada conexión | Le dice a la base de qué organización es la sesión |
| `sec.current_tenant()` | `db/business/001_schema.sql` | Lee `app.tenant_id` dentro de la base |
| Columna `tenant_id` | Cada tabla de negocio | Dice de qué organización es cada fila |
| `enable row level security` | Cada tabla de negocio | Activa RLS en la tabla |
| `force row level security` | Cada tabla de negocio | Hace que aplique también al dueño de la tabla |
| Política `tenant_isolation` | Cada tabla de negocio | `using`: qué filas se pueden **leer**. `with check`: qué filas se pueden **escribir** |
| Rol `app_business` sin `BYPASSRLS` | `db/business/001_schema.sql` | El usuario de la API no puede saltarse RLS |

## Qué tablas llevan RLS

RLS se activa **tabla por tabla**, así que hay que saber cuáles son. Cada tabla cae en uno de tres grupos:

| Grupo | Ejemplos | ¿`tenant_id`? | ¿RLS? |
| --- | --- | --- | --- |
| **Negocio**: datos de una organización | Facturas, productos, clientes, ventas, inventario | Sí | **Sí** |
| **Global**: iguales para todos | Países, monedas, tipos de impuesto del sistema | No | No |
| **Respaldo o basura** | `bak_*`, `bkp_*`, copias manuales | — | Se mueven a otro esquema o se borran |

**La regla es simple: si la tabla tiene `tenant_id`, lleva RLS.** Las globales no tienen la columna y quedan fuera solas.

### Las tablas hijas también

Una tabla de detalle (líneas de factura, por ejemplo) también es de negocio, aunque su organización se pueda deducir del encabezado. Debe tener su propio `tenant_id`:

- sin la columna, la política tendría que hacer un `JOIN` al padre en cada consulta, que es lento;
- con la columna, la política es una comparación directa y usa el índice.

## Cómo aplicarlo

### Base nueva

Ya viene listo: `db/business/001_schema.sql` crea la función, la tabla de ejemplo y su política, y `db/business/002_rls_helpers.sql` agrega las herramientas de abajo. Cada tabla nueva se crea con `tenant_id` y se protege con `sec.apply_tenant_isolation()`.

### Base existente (como una aplicación que ya está en producción)

Por pasos, y por grupos de tablas:

**1. Clasificar las tablas.** Hacer la lista de negocio, globales y respaldos. Revisarla con el equipo.

**2. Agregar y llenar `tenant_id`** en las tablas de negocio que no la tienen o la tienen vacía, desde la tabla padre y por lotes.

**3. Volverla obligatoria** sin bloquear la tabla:

```sql
alter table invoices add constraint invoices_tenant_nn check (tenant_id is not null) not valid;
alter table invoices validate constraint invoices_tenant_nn;   -- no bloquea escrituras
alter table invoices alter column tenant_id set not null;      -- usa el check, es instantáneo
alter table invoices drop constraint invoices_tenant_nn;
```

**4. Índices que empiecen por `tenant_id`**, sin bloquear:

```sql
create index concurrently ix_invoices_tenant on invoices (tenant_id, created_at desc);
```

**5. Activar RLS por grupos.** De menor a mayor riesgo; por ejemplo, catálogos de la organización → clientes → productos e inventario → pedidos y caja → facturas y pagos:

```sql
select * from sec.apply_tenant_isolation('public', array['product_categories', 'tax_rates']);
```

Cada grupo: primero en QA, luego en producción en una ventana tranquila, con 30 minutos de observación y unos días de margen antes del siguiente. Para revertir un grupo:

```sql
alter table product_categories disable row level security;
```

**6. Cuando todos los grupos estén activos**, se puede correr sin lista. Es idempotente:

```sql
select * from sec.apply_tenant_isolation();
```

### Antes de activar: buscar quién consulta sin organización

Con RLS activo, cualquier proceso que se conecte sin `app.tenant_id` deja de ver datos. Antes de activar cada grupo:

- revisar `pg_stat_activity` durante una semana (incluido un cierre de mes) para encontrar todos los procesos que usan la base: APIs, workers, BI, scripts;
- cada uno debe conectarse con la librería (`ITenantConnections` o el DbContext) o con un rol de reportes aparte.

## Mantener todas las bases iguales

La base compartida y las dedicadas deben tener **exactamente las mismas tablas protegidas**:

- **Las mismas migraciones en todas.** Los scripts de `db/business/` se aplican, en el mismo orden, a la compartida y a cada base dedicada. Una tabla nueva llega a todas con su política.
- **Una prueba en el pipeline.** Levantar una base con las migraciones y verificar que no haya huecos:

```sql
select * from sec.rls_gaps;   -- tablas con tenant_id sin protección completa. Debe estar vacía.
```

- **Un chequeo periódico en producción**, en cada base dedicada, con la misma consulta.

`sec.rls_gaps` solo mira las tablas. Para todo lo demás que puede saltarse RLS por accidente, hay una vista que las reúne, y es la que debe usar el pipeline:

```sql
select * from sec.security_gaps;   -- debe devolver 0 filas
```

| Tipo (`kind`) | Qué encontró | Cómo se arregla |
| --- | --- | --- |
| `rls` | Tabla con `tenant_id` sin RLS activo, forzado o sin política | `sec.apply_tenant_isolation(...)` |
| `definer_function` | Función `SECURITY DEFINER` con dueño que se salta RLS, o sin `search_path` | Cambiar el dueño a un rol sin `BYPASSRLS` y fijar `set search_path = public, pg_temp` |
| `view` | Vista de un dueño que se salta RLS | `alter view ... set (security_invoker = true)` |
| `materialized_view` | Vista materializada (no tiene RLS) | Exponerla solo por una vista filtrada, o quitarla |
| `foreign_key` | Llave foránea que no incluye `tenant_id` | Llave compuesta (ver "Casos especiales") |
| `ownership` | `app_business` es dueño de objetos o tiene `BYPASSRLS` | Cambiar el dueño; quitar el permiso |

El script que lo comprueba con casos reales está en `db/tests/business_security.sql`; `db/tests/run.sh` lo corre.

Para ver el estado completo:

```sql
select * from sec.rls_coverage order by table_name;
```

| table_name | has_tenant_id | rls_enabled | rls_forced | has_policy |
| --- | --- | --- | --- | --- |
| countries | f | f | f | f |
| customers | t | t | t | t |
| sales | t | t | t | t |

`countries` es global (sin `tenant_id`) y está bien sin RLS. Cualquier fila con `has_tenant_id = t` y algún `f` es un hueco.

## Tablas nuevas

1. Se crean con `tenant_id bigint not null` y un índice que empiece por `tenant_id`.
2. En la misma migración: `select * from sec.apply_tenant_isolation('public', array['nueva_tabla']);`
3. Si alguien lo olvida, `sec.security_gaps` lo detecta en el pipeline y frena el merge.

## Casos especiales

| Caso | Problema | Qué hacer |
| --- | --- | --- |
| **Llaves foráneas** | No pasan por RLS: un detalle de la organización A podría apuntar a un encabezado de la B | Llaves compuestas: `unique (tenant_id, id)` en el padre y `foreign key (tenant_id, parent_id) references parent (tenant_id, id)` |
| **Vistas** | Corren con los permisos de su dueño. Si el dueño es un superusuario o tiene `BYPASSRLS`, se saltan RLS | Crearlas con `security_invoker = true` (PostgreSQL 15+) o que su dueño sea un rol normal |
| **Funciones `SECURITY DEFINER`** | Corren como su dueño. Con `force row level security`, un dueño normal **sigue filtrado**; un superusuario o `BYPASSRLS` no | Dueño sin `BYPASSRLS` y `search_path` fijo. Las migraciones suelen correr como superusuario: ojo con el dueño de lo que crean |
| **Vistas materializadas** | No tienen RLS | Incluir `tenant_id` y exponerlas solo por una vista filtrada |
| **Dueño de las tablas** | RLS no le aplica sin `force` | `force row level security`, y que la API nunca sea el dueño |
| **Superusuario o `BYPASSRLS`** | Siempre se salta RLS | La API usa `app_business`; las migraciones, el rol dueño; nadie más con esos permisos |
| **Reportes y soporte** | Necesitan ver varias organizaciones | Un rol aparte, con su propia política y auditado, nunca el de la API |

## Probarlo a mano

```sql
-- Conectado como app_business
select count(*) from sales;                          -- 0: sin organización no ve nada
select set_config('app.tenant_id', '5617', false);
select * from sales;                                  -- solo las de 5617
insert into sales (tenant_id, description, amount)
values (4100, 'x', 1);                                -- ERROR: viola la política
```
