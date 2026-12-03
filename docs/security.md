# Seguridad

Qué protege la librería, qué supone de la infraestructura, y qué hallazgos tuvo la revisión con su solución. Cada punto dice **dónde quedó resuelto**, para poder comprobarlo.

## Lo que garantiza, y bajo qué condiciones

| Garantía | Condición |
| --- | --- |
| Una organización solo ve y escribe sus filas | La API se conecta como `app_business` (sin `BYPASSRLS`, sin ser dueño de las tablas), siempre por la librería, y `sec.security_gaps` está vacía |
| La organización sale solo del token | El token lo validó la autenticación de la API, con emisor y audiencia propios del despliegue |
| Una organización suspendida o desconocida no entra | El catálogo está al día: en nivel 3, hasta un día de retraso salvo que se fuerce la sincronización |
| Un despliegue solo conoce su parte del catálogo | Su credencial lleva el claim `cell_id` y el alcance `catalog:read` |

**No la protege** de una API comprometida: la API es quien le dice a la base de qué organización es la sesión, así que quien controle el código o las credenciales de la API puede fijar cualquier `tenant_id` de su base. Por eso las bases dedicadas (niveles 2 a 4) reducen el daño, y los secretos de cada despliegue son independientes.

## Hallazgos de la revisión

| # | Hallazgo | Gravedad | Dónde quedó resuelto |
| --- | --- | --- | --- |
| 1 | Los endpoints `/dev/*` del ejemplo emitían tokens válidos para cualquier organización en ambientes que no eran Production (como `Tier3`) | Crítica | `samples/Api/Program.cs`: solo con `Sample:DevTokens=true` (activo únicamente en los `appsettings` del ejemplo) y nunca en Production |
| 2 | `MapCatalogEndpoint` y `MapCatalogSync` solo exigían un token cualquiera: cualquier usuario podía leer el catálogo de una celda o forzar recargas | Crítica | `MultiTenancyPolicies.CatalogReader` y `CatalogSync`, **por defecto**. Un token con `tenant_id` nunca califica |
| 3 | `app.tenant_id` es de sesión: si una conexión física se comparte entre organizaciones sin reiniciarse, se filtra | Crítica si se configura mal | `ConnectionStringGuard` rechaza `Multiplexing` y `No Reset On Close`; prueba de integración con pool real; ver la sección siguiente |
| 4 | Cada despliegue dedicado recibía los nombres de **todos** los flags, incluso de funciones sin lanzar | Media | `CatalogDocument.ForCell` solo envía flags encendidos para al menos una organización de la celda |
| 5 | El chequeo `tenant-catalog` usado como *liveness* reiniciaba en bucle las instancias durante una caída del catálogo | Media | `MapTenantHealthChecks()`: `/health/live` no revisa nada, `/health/ready` revisa el catálogo |
| 6 | Suspender tardaba hasta un día en nivel 3, y un JWT no se puede revocar | Media | `MaxTokenLifetimeMinutes`; sincronización forzada que responde 503 si la central no responde (ya no "recarga" la copia vieja); procedimiento de suspensión urgente abajo |
| 7 | Los tokens no estaban atados a un despliegue | Media | Emisor y audiencia validados; una audiencia por despliegue (ver Autenticación) |
| 8 | Una organización con `database_id` inexistente terminaba en un 500 | Menor | `TenantMiddleware` responde 403 y `CatalogValidator` la descarta al cargar |
| 9 | Estado mutable compartido en `CentralApiCatalogSource` | Menor | La fuente no guarda estado; la copia local la usa `CatalogRefreshService` solo al arrancar |
| 10 | CORS del ejemplo con cualquier cabecera y método | Menor | Origins, cabeceras y métodos explícitos en el ejemplo |
| 11 | Funciones `SECURITY DEFINER` de la base de Yalo | Alta, a revisar | `sec.definer_gaps`; ver "Funciones y vistas" |
| 12 | IDs de organización repetibles entre despliegues, sobre todo en nivel 4 | Alta | Una sola secuencia central y reservas para el nivel 4 (`ITenantIdAllocator`); ver [organization-ids.md](organization-ids.md) |
| 13 | Endpoints anónimos y conexiones directas de la API actual | Alta | **Pendiente en Yalo**: ver "Lo que sigue a cargo del equipo" |

### 3 · La sesión de base y el pool

Dos correcciones a lo que se dijo al principio de la revisión:

- Npgsql **sí reinicia** la sesión cuando una conexión vuelve al pool (opción por defecto). Con la configuración normal, una conexión reutilizada no hereda el `app.tenant_id` anterior.
- El riesgo real aparece cuando alguien cambia esa configuración o pone algo en medio:

| Configuración | Efecto | Qué hace la librería |
| --- | --- | --- |
| `Multiplexing=true` | Varias conexiones lógicas comparten una física: el `app.tenant_id` se mezcla | Lanza un error al armar la cadena |
| `No Reset On Close=true` | El pool no limpia la sesión: la siguiente petición hereda la organización | Lanza un error al armar la cadena |
| PgBouncer en modo *transaction* | Cada sentencia puede caer en otra conexión física: el valor de sesión se pierde o llega a otro cliente | No lo puede detectar. Usar modo *session*, o conectar directo |
| RDS Proxy | Puede fijar (pin) la conexión cuando hay valores de sesión, perdiendo su ventaja | Probarlo antes de usarlo; mismo criterio que PgBouncer |

Además, la librería fija `app.tenant_id` en **cada** apertura (también vacío cuando no hay organización), y RLS **falla cerrado**: sin valor, no devuelve filas.

Prueba: `IsolationIntegrationTests` alterna dos organizaciones 50 veces sobre el mismo pool y luego abre una conexión sin la librería, que debe ver 0 filas.

```bash
docker compose up -d
MULTITENANCY_TEST_BUSINESS="Host=localhost;Database=business_shared;Username=app_business;Password=app_business" \
  dotnet test
```

### 6 · Suspender de forma urgente

Un JWT no se revoca. Lo que corta el acceso es la organización suspendida en el catálogo, y eso tarda lo que tarde el catálogo en llegar a cada despliegue.

| Nivel | Cuánto tarda | Para que sea inmediato |
| --- | --- | --- |
| 1 y 2 | `RefreshIntervalSeconds` (10 s) | Nada: ya es inmediato |
| 3 | Hasta 24 h | `POST /catalog/sync` en la celda, con un token de operador |
| 4 | No aplica: es configuración del cliente | Acordado por contrato |

Procedimiento:

1. `select catalog.set_tenant_status(<id>, 'suspended');` en el catálogo central.
2. `curl -X POST https://<api-de-la-celda>/catalog/sync -H "Authorization: Bearer $TOKEN_OPERADOR"` (si el despliegue es de nivel 3). Si responde 503, la central no contestó: el despliegue **no** se actualizó.
3. Los tokens ya emitidos dejan de servir en cuanto el catálogo del despliegue marca la suspensión.

Para acotar el tiempo de vida de un token, `MultiTenancy:MaxTokenLifetimeMinutes` (por ejemplo 60) rechaza con 401 los tokens cuya vida (`exp - iat`) lo supere. Con el límite activo, un token sin `iat` o sin `exp` también se rechaza. Está en 0 (sin límite) por defecto para no romper un login existente: se activa cuando el login ya emite tokens cortos.

### 11 · Funciones y vistas

`FORCE ROW LEVEL SECURITY` hace que la política aplique también al **dueño de la tabla**. Por eso una función `SECURITY DEFINER` cuyo dueño es un rol normal, o una vista de ese dueño, **sigue filtrada**: la prueba `db/tests/business_security.sql` lo comprueba.

Lo que ningún `FORCE` frena es un **superusuario** o un rol con `BYPASSRLS`. Y las migraciones suelen correr con uno, así que toda función o vista que creen hereda ese dueño. Las verificaciones:

| Vista | Qué lista |
| --- | --- |
| `sec.definer_gaps` | Funciones `SECURITY DEFINER` con dueño que se salta RLS, o sin `search_path` fijo |
| `sec.view_gaps` | Vistas de un dueño que se salta RLS y sin `security_invoker = true` |
| `sec.matview_gaps` | Vistas materializadas (no tienen RLS) |
| `sec.fk_gaps` | Llaves foráneas entre tablas de negocio que no incluyen `tenant_id` |
| `sec.owner_gaps` | Objetos de `app_business`, o `app_business` con `BYPASSRLS` |
| `sec.rls_gaps` | Tablas con `tenant_id` sin RLS activo, forzado y con política |
| **`sec.security_gaps`** | Todo lo anterior junto. **Debe devolver 0 filas** |

Arreglo de una función marcada: cambiarle el dueño a un rol sin `BYPASSRLS` y fijarle `set search_path = public, pg_temp`.

Para Yalo, el primer paso es correr `sec.definer_gaps` en la base actual: dice cuáles de los procedimientos de configuración inicial se saltan RLS.

### 12 · IDs de organización

Un `tenant_id` identifica a una sola organización en cualquier nivel. Todos los ids salen de una secuencia en el catálogo central (`catalog.next_tenant_id()`); el nivel 3 los pide a la central y el nivel 4 usa una reserva prestada por adelantado. La columna del id no tiene identity, así que un insert que se salte el allocator falla. Detalle, límites y qué no se puede garantizar en el nivel 4: [organization-ids.md](organization-ids.md).

- **Catálogo:** `catalog.tenant_id_leases` registra a qué celda se prestó cada id. Un id reservado (`tenant_id_ranges`) o prestado a una celda no se puede crear en otra (probado en `db/tests/catalog_ranges.sql` y `catalog_allocation.sql`).
- **Rol `catalog_allocator`:** solo puede pedir ids; no lee ni cambia nada más del catálogo.
- **Endpoint de reservas:** solo una credencial de despliegue con `cell_id` y scope `catalog:allocate`, sin `tenant_id`.
- **Rangos por bloque (opcional):** `MultiTenancy:TenantIdRange` sigue disponible para bloques reservados a mano antes de este diseño. No se aplica cuando el catálogo viene de la central.

Nota: un cliente de nivel 4 **no puede** fabricar tokens válidos en la central. Sus tokens, si usa un emisor propio, solo los acepta su despliegue; la central nunca confía en ese emisor. El riesgo de los IDs es la colisión de datos y de reportes, no la suplantación en la central.

## Lo que sigue a cargo del equipo

La librería no puede resolver esto. Se cierra en la API actual de Yalo, y hasta entonces RLS no lo cubre:

- **Endpoints anónimos** que reciben la organización en el body o la URL (por ejemplo `AIChatService` y `RecuperacionDataFacturas`): hay que pasarlos a token o a una clave de integración que fije la organización en el servidor.
- **Conexiones directas** (`PeticionesSQL`, con organización fija en 5, y cualquier `new NpgsqlConnection`): deben pasar por `ITenantConnections`. Una prueba en el pipeline que falle ante un `new NpgsqlConnection` fuera de la librería evita que vuelvan.
- **Procedimientos almacenados**: correr `sec.definer_gaps` y corregir lo que marque.
- **Emisión de tokens**: que el login ponga la audiencia del despliegue de la organización y, cuando se pueda, tokens de 60 minutos o menos con renovación.
- **Archivo de copia local** (`SnapshotPath`): contiene los nombres de las organizaciones de la celda. Permisos solo para el usuario del proceso, y en un volumen del ambiente.
- **Credencial del despliegue** (`MultiTenancy__CentralApi__AccessToken`): hoy dura hasta 30 días en el ejemplo. En producción, vigencia corta con rotación automática.

## Lista de verificación de un despliegue

- [ ] La cadena de conexión no tiene `Multiplexing` ni `No Reset On Close` (la librería lo rechaza).
- [ ] Sin PgBouncer en modo *transaction*; RDS Proxy probado.
- [ ] `/health/live` en el *liveness* del orquestador y `/health/ready` en el del balanceador. Nunca el catálogo en *liveness*.
- [ ] Autenticación con `ValidateIssuer`, `ValidateAudience` y `ValidateLifetime` en `true`, y una audiencia distinta por despliegue.
- [ ] `MaxTokenLifetimeMinutes` activo cuando el login emite tokens cortos.
- [ ] `MapCatalogEndpoint()` y `MapCatalogSync()` con sus políticas por defecto (o una política propia más estricta, nunca más laxa).
- [ ] Tokens de despliegue con `cell_id` y `scope: catalog:read`, sin `tenant_id`. Tokens de operador con `scope: catalog:sync`, sin `tenant_id`.
- [ ] `/dev/*` y `Sample:DevTokens` no existen fuera del ejemplo.
- [ ] CORS con los orígenes reales del frontend.
- [ ] `select * from sec.security_gaps` devuelve 0 filas en cada base de negocio (`db/tests/run.sh` en el pipeline y un chequeo periódico en producción).
- [ ] La secuencia `catalog.tenant_id_seq` arranca por encima del mayor id en uso, y la columna del id de organizaciones no tiene identity (`ValueGeneratedNever()` en EF Core).
- [ ] Cada cliente de nivel 4 tiene su celda y su reserva de ids registradas en la central **antes** de entregarle el despliegue.
- [ ] `app_business` sin `BYPASSRLS` y sin ser dueño de nada.

## Cómo comprobarlo todo

```bash
# Base de datos: rangos de IDs, aislamiento RLS y verificaciones (necesita PostgreSQL y un superusuario)
docker compose up -d
PGHOST=localhost PGUSER=postgres PGPASSWORD=postgres db/tests/run.sh

# Librería: pruebas unitarias y la de aislamiento con pool real
MULTITENANCY_TEST_BUSINESS="Host=localhost;Database=business_shared;Username=app_business;Password=app_business" \
  dotnet test
```
