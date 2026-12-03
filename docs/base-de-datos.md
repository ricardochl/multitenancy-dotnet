# Base de datos

Hay dos tipos de base:

- **Catálogo** (`db/catalog/`): una sola. Dice quién es cada organización, dónde vive y qué flags tiene.
- **Negocio** (`db/business/`): una compartida y una por cada organización de nivel 2, 3 o 4. Todas con **el mismo esquema**.

Los scripts están numerados y se aplican una sola vez, en orden (por ejemplo, con DbUp).

## Catálogo

| Tabla | Qué guarda |
| --- | --- |
| `catalog.cells` | Cada despliegue (compartido o dedicado) y su `api_url`. |
| `catalog.databases` | Cada base de negocio y el **nombre** de su cadena de conexión de escritura y de lectura. Nunca contraseñas. |
| `catalog.tenants` | Cada organización: nombre, nivel (1 a 4), estado (`active`, `migrating`, `suspended`), base y plan. |
| `catalog.feature_flags`, `catalog.feature_flag_overrides` | Ver [feature-flags.md](feature-flags.md). |
| `catalog.tenant_id_seq`, `catalog.tenant_id_leases` | La secuencia de la que salen todos los ids de organización y las reservas de ids prestadas a cada celda (nivel 4). Ver [ids-de-organizacion.md](ids-de-organizacion.md). |
| `catalog.tenant_id_ranges` | Bloques de ids reservados a mano para una celda (opcional). Los rangos no se solapan, y un ID reservado no puede crearse en otra celda. |
| `catalog.version` | Número que sube con cada cambio. Las APIs lo revisan para saber si recargar. |
| `catalog.audit_log` | Quién cambió qué, antes y después. Lo llena un trigger; quién se toma de `app.user_id`. |

Roles:
- `catalog_reader`: solo lectura. Es el que usan las APIs.
- Las funciones de administración (`set_tenant_status`, `flag_*`) se dan a un rol administrativo aparte.

## Negocio

Toda tabla de negocio cumple:

1. **`tenant_id bigint not null`.**
2. **Índice que empiece por `tenant_id`**, porque toda consulta filtra por él.
3. **RLS activado y forzado** con la política de aislamiento:

```sql
alter table sales enable row level security;
alter table sales force row level security;
create policy tenant_isolation on sales
    using (tenant_id = sec.current_tenant())
    with check (tenant_id = sec.current_tenant());
```

`sec.current_tenant()` lee `app.tenant_id`, que la librería fija en cada conexión. Sin ese valor, RLS no devuelve filas.

Para aplicarla a muchas tablas, activarla por grupos y verificar que no falte ninguna, ver [rls.md](rls.md). `select * from sec.security_gaps` reúne todas las verificaciones (tablas, funciones, vistas, llaves foráneas y dueños) y debe devolver 0 filas.

Roles:
- `app_business`: el de las APIs. **Sin `BYPASSRLS` y sin ser dueño de las tablas**: RLS no aplica al dueño ni a un rol con `BYPASSRLS`.
- Las migraciones corren con el rol dueño.

### Cuidado con las llaves foráneas

Las llaves foráneas no pasan por RLS: un detalle de la organización A podría apuntar a un encabezado de la B si el id existe. Para evitarlo, en las relaciones de negocio se usan llaves compuestas:

```sql
alter table orders add unique (tenant_id, id);
alter table order_lines
    add foreign key (tenant_id, order_id) references orders (tenant_id, id);
```

### Vistas y funciones

- Las vistas deben crearse con `security_invoker = true` (PostgreSQL 15+), o filtrar por `sec.current_tenant()`.
- Las funciones `SECURITY DEFINER` corren como su dueño. Si el dueño es un superusuario o tiene `BYPASSRLS` (lo normal cuando las crea una migración), se saltan RLS: asignarles un dueño sin `BYPASSRLS` y fijar su `search_path`. Con `force row level security`, un dueño normal sigue filtrado.
- Las vistas materializadas no tienen RLS: incluir `tenant_id` y exponerlas solo a través de una vista filtrada.

## Conexiones

`catalog.databases` guarda el nombre de la cadena (`BusinessShared`), y la aplicación la busca en `ConnectionStrings:BusinessShared`. Así:
- las contraseñas nunca están en el catálogo;
- cada despliegue puede tener sus propias credenciales con los mismos nombres;
- rotar una contraseña no toca el catálogo.
