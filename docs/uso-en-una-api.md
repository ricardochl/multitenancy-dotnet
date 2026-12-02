# Uso en una API

## 1. Instalar

```xml
<PackageReference Include="MultiTenancy" Version="0.2.*" />
```

Compila para `net8.0` y `net10.0`. Se puede usar con .NET 8, pero lo ideal es .NET 10 (LTS).

## 2. Registrar

```csharp
builder.Services.AddMultiTenancy(builder.Configuration, o =>
{
    o.ApplicationName = "pos-api";           // application_name en PostgreSQL
    o.Claims.TenantId = "tenant_id";         // nombre del claim con la organización
});

// DbContext de negocio: sin cadena de conexión; la pone el interceptor.
builder.Services.AddDbContext<BusinessDb>((sp, o) => o.UseNpgsql().AddMultiTenancyInterceptors(sp));

var app = builder.Build();
app.UseAuthentication();
app.UseMultiTenancy();      // siempre después de UseAuthentication
app.UseAuthorization();
app.MapTenantContext();     // GET /me/context
app.MapTenantHealthChecks();  // /health/live: el proceso está vivo · /health/ready: ya conoce a sus organizaciones
```

En la API central, además, el endpoint que leen los ambientes de nivel 3:

```csharp
app.MapCatalogEndpoint();   // GET /catalog, /catalog/version
```

Ya viene protegido: solo entra una **credencial de despliegue** (claim `cell_id`, alcance `catalog:read` y sin `tenant_id`). Un token de usuario nunca entra. Para exigir más (por ejemplo, una IP), se agrega `.RequireAuthorization("mi-politica")`; para usar otra política en lugar de la de la librería, `MapCatalogEndpoint(policy: "mi-politica")`.

Y, para sincronizar el catálogo sin esperar al siguiente refresco (útil con intervalos largos, como el diario del nivel 3):

```csharp
app.MapCatalogSync();   // POST /catalog/sync[?force=true]
```

También viene protegido: solo un **operador** (alcance `catalog:sync`, sin `tenant_id`). Responde 503 si la fuente del catálogo no contesta, para que quien lo llame sepa que el despliegue no se actualizó.

Los dos chequeos de salud responden preguntas distintas. `/health/live` no revisa nada: es para el *liveness* del orquestador. `/health/ready` revisa que el catálogo esté cargado: es para el balanceador. Si el catálogo se usara como *liveness*, una caída de la central haría que el orquestador reinicie en bucle las instancias que no tienen copia local.

## 3. Configurar

```json
{
  "MultiTenancy": {
    "CatalogSource": "Database",
    "CatalogConnectionName": "Catalog",
    "CellId": "central",
    "RefreshIntervalSeconds": 10,
    "ApplyPostgresSession": true,
    "MaxTokenLifetimeMinutes": 0,
    "TenantIdRange": { "From": 8000, "To": 8999 },
    "Claims": { "TenantId": "tenant_id", "UserId": "sub", "BranchId": "branch_id" }
  },
  "ConnectionStrings": {
    "Catalog": "Host=...;Database=catalog;Username=catalog_reader;Password=...",
    "BusinessShared": "Host=...;Database=business_shared;Username=app_business;Password=..."
  }
}
```

- `Catalog` es la base de catálogo, con el rol de solo lectura `catalog_reader`.
- Hay una cadena por cada nombre que aparece en `catalog.databases` (`write_connection_name` y `read_connection_name`). En producción van en el gestor de secretos, no en `appsettings.json`.
- Si el token de tu sistema usa otros nombres de claim (por ejemplo `CodOrganizacion`), se cambian en `Claims`.
- `CellId` es la celda que atiende este despliegue. Las organizaciones de otra celda reciben 421 con su `apiUrl`.
- Para los niveles 3 y 4, ver la configuración de cada uno en [niveles-y-catalogo.md](niveles-y-catalogo.md).

## 4. Usar

### Leer la organización

```csharp
app.MapGet("/whoami", (TenantContext t) => new { t.TenantId, t.Name, t.Tier, t.Plan });
```

### EF Core

El DbContext recibe `TenantContext` para el filtro global y para asignar la organización al insertar:

```csharp
public sealed class BusinessDb(DbContextOptions<BusinessDb> o, TenantContext tenant) : DbContext(o)
{
    protected override void OnModelCreating(ModelBuilder b) =>
        b.Entity<Sale>().HasQueryFilter(s => s.TenantId == tenant.TenantId);

    public override Task<int> SaveChangesAsync(CancellationToken ct = default)
    {
        foreach (var e in ChangeTracker.Entries<Sale>().Where(e => e.State == EntityState.Added))
            e.Entity.TenantId = tenant.RequireTenantId();
        return base.SaveChangesAsync(ct);
    }
}
```

Ver el ejemplo completo en [`samples/Api/BusinessDb.cs`](../samples/Api/BusinessDb.cs).

### Sin EF Core (Dapper o Npgsql)

```csharp
app.MapGet("/sales/summary", async (ITenantConnections connections) =>
{
    await using var cn = await connections.OpenAsync();   // base correcta + app.tenant_id
    return await cn.QuerySingleAsync<Summary>("select count(*), sum(amount) from sales");
});
```

### Feature flags

```csharp
if (flags.IsEnabled("new_cash_close", tenant)) { ... }
```

Ver [feature-flags.md](feature-flags.md).

### Trabajos en segundo plano

```csharp
var tenantId = tenant.TenantId;                // se captura en el request
_ = Task.Run(async () =>
{
    await using var scope = scopes.Create(tenantId);
    var db = scope.ServiceProvider.GetRequiredService<BusinessDb>();
    ...
});
```

### Réplica de lectura

```csharp
app.MapGet("/sales/latest", ...).WithMetadata(new UsePrimaryAttribute());     // GET que lee de escritura
app.MapPost("/reports/preview", ...).WithMetadata(new UseReadReplicaAttribute()); // POST que lee de la réplica
```

En controladores, `[UsePrimary]` y `[UseReadReplica]` como atributos de clase o de método.

## Reglas para el equipo

1. La organización sale de `TenantContext`. Nunca del body, la URL ni un header.
2. Ninguna API hace `new NpgsqlConnection`. Toda conexión de negocio pasa por el DbContext o por `ITenantConnections`.
3. Nadie consulta las tablas del catálogo directo: solo `ITenantCatalog`.
4. Los flags se evalúan en el backend con `IFeatureFlags`. El frontend solo lee `/me/context`.
5. Un trabajo fuera del request captura la organización y abre su propio scope con `ITenantScopeFactory`. Nunca reutiliza el DbContext del request.
6. Toda tabla de negocio nueva lleva `tenant_id NOT NULL`, índice que empiece por `tenant_id` y política RLS (ver [base-de-datos.md](base-de-datos.md)).
