# multitenancy-dotnet

Librería .NET para multi-tenancy: contexto por organización, catálogo de tenants, conexión por tenant, row-level security y feature flags. Incluye una API de ejemplo en .NET y un frontend en Angular 22.

## Qué resuelve

En cada request, la librería:

1. **Sabe de qué organización es.** La toma del token y la valida contra el catálogo.
2. **Se conecta a la base correcta.** La compartida o una dedicada, en escritura o en réplica.
3. **Aísla los datos.** Filtro de EF Core más RLS en PostgreSQL con `app.tenant_id`.
4. **Evalúa feature flags.** En memoria, por organización, nivel, plan o porcentaje.

Todo sin consultar una base por request: el catálogo vive en memoria y se refresca solo cuando cambia.

## Cuatro niveles, un solo código

| Nivel | Qué tiene | Quién opera la infraestructura |
| --- | --- | --- |
| 1 · Compartido | Todo compartido; RLS separa los datos | Nosotros |
| 2 · Base dedicada | Infraestructura compartida, base propia | Nosotros |
| 3 · Infraestructura dedicada | API y bases propias | Nosotros |
| 4 · Operado por el cliente | Igual que el 3, en la infraestructura del cliente | El cliente |

Ver [docs/tiers.md](docs/tiers.md) y [docs/tiers-and-catalog.md](docs/tiers-and-catalog.md).

## Uso rápido

```csharp
builder.Services.AddMultiTenancy(builder.Configuration);
builder.Services.AddDbContext<BusinessDb>((sp, o) => o.UseNpgsql().AddMultiTenancyInterceptors(sp));

app.UseAuthentication();
app.UseMultiTenancy();
app.UseAuthorization();
app.MapTenantContext();   // GET /me/context

app.MapPost("/cash-register/close", (TenantContext t, IFeatureFlags flags) =>
    flags.IsEnabled("new_cash_close", t) ? NewFlow() : CurrentFlow());
```

## Estructura

```
src/MultiTenancy/         la librería (net8.0 y net10.0)
tests/MultiTenancy.Tests/ pruebas unitarias (xUnit)
tests/MultiTenancy.E2E/   pruebas e2e por HTTP sobre el API de ejemplo
db/catalog/               esquema del catálogo: tenants, bases, flags, auditoría
db/business/              esquema de negocio con RLS, herramientas para aplicarlo y verificaciones de seguridad (el mismo en todas las bases)
db/tests/                 pruebas SQL: rangos de IDs, aislamiento RLS y verificaciones (run.sh)
db/sample/                datos del ejemplo
samples/Api/              API .NET que consume la librería
samples/web/              Angular 22: /me/context, *ifFlag y flagGuard
docs/                     documentación
```

## Documentación

- [Arquitectura](docs/architecture.md)
- [Niveles de aislamiento](docs/tiers.md)
- [Cómo usa cada nivel la librería y el catálogo central](docs/tiers-and-catalog.md)
- [Uso en una API](docs/api-usage.md)
- [IDs de organización](docs/organization-ids.md): cómo se garantiza que no se repitan en ningún nivel
- [Implementación por nivel](docs/implementation/README.md): una guía para cada nivel
- [Seguridad](docs/security.md): qué protege, hallazgos de la revisión y lista de verificación
- [Implementar en una API existente](docs/implement-in-the-api.md)
- [Implementar en un frontend existente](docs/implement-in-the-frontend.md)
- [Autenticación y accesos](docs/auth.md)
- [Feature flags](docs/feature-flags.md)
- [Base de datos](docs/database.md)
- [Row-level security (RLS)](docs/rls.md)
- [Frontend](docs/frontend.md)
- [Ejecutar el ejemplo](docs/run-the-sample.md)
- [Pruebas](docs/testing.md)

## Ejecutar

```bash
docker compose up -d
dotnet test
cd samples/Api && dotnet run
cd samples/web && npm install && npx ng serve
```

Detalles en [docs/run-the-sample.md](docs/run-the-sample.md).

## Autor

Ricardo Chavarria
