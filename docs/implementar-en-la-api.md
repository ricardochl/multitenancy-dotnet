# Implementar en una API existente

Guía paso a paso para adoptar la librería en una API ASP.NET Core que ya está en producción. Cada paso se despliega por separado y se puede revertir. La referencia de cada pieza está en [uso-en-una-api.md](uso-en-una-api.md).

## Resumen

| Paso | Qué cambia | ¿Cambia el comportamiento? |
| --- | --- | --- |
| 1 | Catálogo con todas las organizaciones | No |
| 2 | Registrar la librería y el middleware | No |
| 3 | Conexiones por la librería | No (todas apuntan a la misma base) |
| 4 | Leer la organización de `TenantContext` | No |
| 5 | Flags y `/me/context` | Solo lo que se encienda con flags |
| 6 | Filtro de EF Core y organización al insertar | Sí: primera capa de aislamiento |
| 7 | Trabajos en segundo plano | No, si se hace bien |
| 8 | Conexiones directas (Dapper, SQL a mano) | No |
| 9 | RLS en la base | Sí: última capa de aislamiento |

## 1. Cargar el catálogo

Crear la base de catálogo con `db/catalog/` y cargar **todas las organizaciones existentes** en nivel 1, apuntando a la base actual:

```sql
insert into catalog.cells values ('central', 'Shared infrastructure', 'https://api.example.com');
insert into catalog.databases values ('shared', 'central', 'Current database', 'Business', 'BusinessReplica');

insert into catalog.tenants (tenant_id, name, tier, database_id, plan)
select id, name, 1, 'shared', coalesce(plan, 'basic')
from staging.current_organizations;   -- exportada de la base actual
```

Al terminar, el catálogo debe tener una fila por cada organización que existe en la base. Una que falte recibirá 403.

## 2. Registrar la librería

```csharp
builder.Services.AddMultiTenancy(builder.Configuration, o =>
{
    o.ApplicationName = "pos-api";
    o.CellId = "central";
    o.Claims.TenantId = "CodOrganizacion";   // el claim que ya emite el login actual
    o.ApplyPostgresSession = true;           // inofensivo mientras no haya RLS
});

app.UseAuthentication();
app.UseMultiTenancy();        // después de UseAuthentication
app.UseAuthorization();
app.MapTenantHealthChecks();   // /health/live y /health/ready
```

Configuración:

```json
{
  "MultiTenancy": { "CatalogSource": "Database", "CellId": "central" },
  "ConnectionStrings": {
    "Catalog": "Host=...;Database=catalog;Username=catalog_reader;Password=...",
    "Business": "la misma cadena que la API usa hoy",
    "BusinessReplica": "la cadena de la réplica que usa hoy"
  }
}
```

**Verificar:** las rutas anónimas siguen funcionando; las autenticadas siguen funcionando para todas las organizaciones; `/health/live` y `/health/ready` responden *Healthy*.

## 3. Conexiones por la librería

Reemplazar el registro actual del DbContext para que la cadena la ponga la librería:

```csharp
// Antes
builder.Services.AddDbContext<AppDb>(o => o.UseNpgsql(builder.Configuration.GetConnectionString("Business")));

// Después
builder.Services.AddDbContext<AppDb>((sp, o) => o.UseNpgsql().AddMultiTenancyInterceptors(sp));
```

Si la API ya tenía su propio interceptor o proveedor de cadenas (para elegir escritura o réplica), se borra: la librería hace lo mismo con `GET` → réplica, el resto → escritura, y los atributos `[UsePrimary]` y `[UseReadReplica]`.

Los interceptores propios que hacen otra cosa (auditoría, fechas de modificación) se quedan.

**Verificar:** misma funcionalidad y mismos tiempos de respuesta. En PostgreSQL, `select application_name from pg_stat_activity` muestra el nombre configurado.

## 4. Leer la organización de `TenantContext`

En lugar de leer el claim en cada controlador:

```csharp
// Antes
var org = long.Parse(User.FindFirst("CodOrganizacion")!.Value);

// Después
public class InvoicesController(AppDb db, TenantContext tenant) : ControllerBase
{
    var org = tenant.TenantId;
}
```

- No hace falta cambiar todo de una vez. Si hay un helper muy usado (por ejemplo, un `ClaimsBuilder`), se cambia por dentro para que lea de `TenantContext` y los controladores no se tocan.
- **Quitar cualquier organización que llegue en el body, la URL o un header.** Es la regla más importante.

## 5. Feature flags y `/me/context`

```csharp
app.MapTenantContext();   // GET /me/context
```

```csharp
if (flags.IsEnabled("new_cash_close", tenant))
    return await newFlow.RunAsync();
return await currentFlow.RunAsync();
```

Ver [feature-flags.md](feature-flags.md).

## 6. Filtro de EF Core y organización al insertar

Primera capa de aislamiento. El DbContext recibe `TenantContext`:

```csharp
public sealed class AppDb(DbContextOptions<AppDb> options, TenantContext tenant) : DbContext(options)
{
    protected override void OnModelCreating(ModelBuilder b)
    {
        // Para cada entidad con TenantId: filtro global.
        foreach (var entity in b.Model.GetEntityTypes()
                     .Where(e => e.FindProperty("TenantId") is not null))
        {
            var p = Expression.Parameter(entity.ClrType, "e");
            var filter = Expression.Lambda(
                Expression.Equal(
                    Expression.Property(p, "TenantId"),
                    Expression.Property(Expression.Constant(tenant), nameof(TenantContext.TenantId))),
                p);
            b.Entity(entity.ClrType).HasQueryFilter(filter);
        }
    }

    public override Task<int> SaveChangesAsync(CancellationToken ct = default)
    {
        foreach (var e in ChangeTracker.Entries().Where(e => e.Metadata.FindProperty("TenantId") is not null))
        {
            if (e.State == EntityState.Added)
                e.Property("TenantId").CurrentValue = tenant.RequireTenantId();
            else if (e.State == EntityState.Modified && e.Property("TenantId").IsModified)
                throw new InvalidOperationException("A row cannot change tenant.");
        }
        return base.SaveChangesAsync(ct);
    }
}
```

Si las entidades llaman a la columna distinto (por ejemplo `Codorganizacion`), se usa ese nombre.

- Activarlo detrás de un feature flag o de una opción, primero en QA.
- Revisar cada `IgnoreQueryFilters()` que exista: debe tener una razón.
- **Verificar** con dos organizaciones: con el token de A, pedir por ID un registro de B debe dar 404.

## 7. Trabajos en segundo plano

Todo `Task.Run`, cola o job que use la base debe capturar la organización y abrir su propio scope:

```csharp
// Antes: usa el DbContext del request desde otro hilo. Falla o, peor, no tiene organización.
_ = Task.Run(() => db.Invoices.Where(...).ToListAsync());

// Después
var tenantId = tenant.TenantId;
_ = Task.Run(async () =>
{
    await using var scope = scopes.Create(tenantId);
    var db = scope.ServiceProvider.GetRequiredService<AppDb>();
    ...
});
```

Las colas guardan el `tenantId` junto con cada mensaje.

## 8. Conexiones directas

Buscar en el código `new NpgsqlConnection`, `new SqlConnection` y cadenas leídas directo de la configuración. Cada una se reemplaza:

```csharp
// Antes
await using var cn = new NpgsqlConnection(config.GetConnectionString("Business"));

// Después
await using var cn = await connections.OpenAsync();   // ITenantConnections
```

Sin esto, esas consultas no tendrán `app.tenant_id` y, con RLS activo, no devolverán nada.

Una prueba en el pipeline puede impedir que vuelvan: fallar si aparece `new NpgsqlConnection` fuera de la librería.

## 9. RLS en la base

La última capa. Se hace después de los pasos anteriores, porque RLS deja sin datos a todo lo que no pase por la librería. Ver [rls.md](rls.md): clasificar tablas, llenar `tenant_id`, activar por grupos y verificar con `sec.rls_gaps`.

## Antes de dar por terminado

- [ ] Todas las organizaciones existentes están en el catálogo.
- [ ] Ningún endpoint toma la organización del body, la URL ni un header.
- [ ] No hay `new NpgsqlConnection` fuera de la librería.
- [ ] Todos los trabajos en segundo plano usan `ITenantScopeFactory`.
- [ ] El filtro global está activo y probado con dos organizaciones.
- [ ] `sec.rls_gaps` está vacía en todas las bases de negocio.
- [ ] El usuario de base de la API no es dueño de las tablas ni tiene `BYPASSRLS`.
- [ ] `/health/ready` es el chequeo del balanceador y `/health/live` el *liveness* del orquestador (nunca el catálogo como *liveness*).
- [ ] La cadena de conexión no tiene `Multiplexing` ni `No Reset On Close`, y no hay PgBouncer en modo *transaction* delante de la base.
- [ ] La autenticación valida emisor, audiencia y vigencia.
- [ ] `select * from sec.security_gaps` devuelve 0 filas en cada base de negocio (incluye funciones `SECURITY DEFINER`, vistas, llaves foráneas y dueños).

Ver [seguridad.md](seguridad.md) para la lista completa.
