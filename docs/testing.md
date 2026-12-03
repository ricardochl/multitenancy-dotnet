# Pruebas

Esta librería es una **referencia**: el equipo desarrolla su propio módulo. Las pruebas de aquí sirven de especificación de comportamiento (qué debe hacer el módulo y cómo se comprueba).

| Capa | Dónde | Necesita | Qué comprueba |
| --- | --- | --- | --- |
| Unitarias (.NET) | `tests/MultiTenancy.Tests/` | Nada | Reglas aisladas: middleware, políticas, flags, sincronización, modos de conexión |
| Integración (.NET) | `IsolationIntegrationTests` | PostgreSQL (`MULTITENANCY_TEST_BUSINESS`) | Dos organizaciones alternando sobre el mismo pool real |
| SQL | `db/tests/run.sh` | PostgreSQL | RLS, reservas y pool de ids, rangos |
| **e2e HTTP** | `tests/MultiTenancy.E2E/` | Ver abajo | Todo el recorrido por HTTP: token → middleware → catálogo → conexión → RLS |

## e2e HTTP

Levanta el API de ejemplo en memoria (`WebApplicationFactory<Program>`) con un catálogo tomado de la configuración, y la llama con tokens reales. No usa navegador.

**Sin base de datos** (siempre corren):

- `TenantResolutionTests`: sin token 401; audiencia de otro despliegue 401; token que vive más de lo permitido 401; la organización sale solo del token (un header o parámetro se ignora); organización desconocida, no numérica, suspendida o sin base 403; en migración lee y no escribe (423); token sin organización 403; organización de otra celda 421 con la `apiUrl`.
- `FeatureFlagTests`: el backend decide el flag por organización y `/me/context` trae la misma decisión.
- `EndpointProtectionTests`: `/health/live` y `/health/ready`; un usuario no puede sincronizar ni bajar el catálogo central.

**Con PostgreSQL** (`[RequiresDatabaseFact]`, se omiten sin la variable):

- `DataIsolationTests`: lo que escribe una organización no lo ve la otra; la organización de una fila nueva sale del token y no del body; el resumen sin EF Core también aísla; alternar 30 veces y 40 peticiones concurrentes no mezclan datos.

```bash
docker compose up -d
export MULTITENANCY_TEST_BUSINESS="Host=localhost;Database=business_shared;Username=app_business;Password=app_business"
dotnet test tests/MultiTenancy.E2E
```

Las filas que escriben llevan un marcador único y se borran al terminar, con la misma cuenta restringida (RLS solo le deja borrar las suyas).

> Estado: estas pruebas se escribieron sin compilador de .NET en el entorno y **no se han compilado ni ejecutado**. Hay que correrlas antes de tomarlas como referencia.

## Lo que todavía no cubren

- Alta de organizaciones con ids concurrentes (el ejemplo no tiene endpoint de alta; hoy solo hay pruebas SQL).
- Catálogo caído con instancias vivas pero fuera de rotación (necesita la fuente `Database` y poder apagarla).
- Flujo del frontend (login, 421, cambio de API) con navegador.
