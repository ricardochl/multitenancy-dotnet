# Ejecutar el ejemplo

## Requisitos

- Docker
- .NET SDK 10
- Node.js 22

## 1. Bases de datos

```bash
docker compose up -d
```

Crea cinco bases y aplica los scripts de `db/`:

| Base | Para qué |
| --- | --- |
| `catalog` | Organizaciones, bases y flags |
| `business_shared` | Base compartida (nivel 1) |
| `business_dedicated_7001` | Base dedicada de Restaurant Group (nivel 2) |
| `business_tier3` | Base del despliegue dedicado de la cadena de bodegas (nivel 3) |
| `business_customer_hosted` | Base del despliegue operado por el cliente (nivel 4) |

## 2. API

```bash
cd samples/Api
dotnet run                                   # API central en :5080 (niveles 1 y 2, catálogo en base de datos)
dotnet run --launch-profile customer-hosted  # o bien: nivel 4 en :5080, catálogo en configuración
```

### Nivel 3 (opcional)

Con la API central corriendo en :5080, levanta un segundo despliegue en :5081 que lee el catálogo central de su celda:

```bash
# Credencial del despliegue (en producción va en el gestor de secretos)
TOKEN=$(curl -s "http://localhost:5080/dev/catalog-token?cell=bodega" | sed 's/.*"token":"\([^"]*\)".*/\1/')

cd samples/Api
MultiTenancy__CentralApi__AccessToken=$TOKEN dotnet run --launch-profile tier3
```

Sincroniza una vez al día y guarda su copia local en `samples/Api/data/catalog-snapshot.json`. Para que un cambio del catálogo central llegue antes, fuerza la sincronización con un token de **operador** (un token de usuario recibe 403):

```bash
OPERATOR=$(curl -s "http://localhost:5081/dev/operator-token" | sed 's/.*"token":"\([^"]*\)".*/\1/')
curl -X POST http://localhost:5081/catalog/sync -H "Authorization: Bearer $OPERATOR"

# Comprobar que un token de usuario NO puede:
USER_TOKEN=$(curl -s "http://localhost:5081/dev/token?tenant=6001" | sed 's/.*"token":"\([^"]*\)".*/\1/')
curl -i -X POST http://localhost:5081/catalog/sync -H "Authorization: Bearer $USER_TOKEN"   # 403
```

Cada despliegue acepta solo tokens emitidos para él (audiencia): un token de :5080 recibe 401 en :5081. Los endpoints `/dev/*` existen solo porque los `appsettings` del ejemplo activan `Sample:DevTokens`; en cualquier otro ambiente no existen.

Para probar que sobrevive a una caída de la central: detén la API de :5080, reinicia la de :5081 y entra como Bodega Centro.

## 3. Pruebas

```bash
# Base de datos: rangos de IDs, aislamiento RLS y verificaciones de seguridad
PGHOST=localhost PGUSER=postgres PGPASSWORD=postgres db/tests/run.sh

# Librería. Con la variable, incluye la prueba de aislamiento con pool real
MULTITENANCY_TEST_BUSINESS="Host=localhost;Database=business_shared;Username=app_business;Password=app_business" \
  dotnet test
```

## 4. Frontend

```bash
cd samples/web
npm install
npx ng serve
```

Abre http://localhost:4200 y entra con cada organización.

## Qué deberías ver

### Catálogo en base de datos (`dotnet run`)

| Organización | Ventas que ve | `new_cash_close` | `ai_chat` | Por qué |
| --- | --- | --- | --- | --- |
| 5617 Fogon Grill | Las suyas, de la base compartida | encendido | encendido | Excepción de piloto; plan pro |
| 4100 Corner Store | Las suyas, de la base compartida | apagado | apagado | Fuera del 10 % (su cubeta es 38); plan basic |
| 7001 Restaurant Group | Las suyas, de su base dedicada | apagado | encendido | Excepción en false; plan pro |
| 9999 Suspended Customer | — | — | — | 403: organización suspendida |
| 6001 Bodega Centro | Las suyas, de `business_tier3`, vía la API de :5081 | apagado | encendido | La central responde 421 con su `apiUrl` y la app cambia a :5081; fuera del 10 % (cubeta 90); plan pro |
| 6002 Bodega Norte | Las suyas, vía :5081 | apagado | apagado | Fuera del 10 % (cubeta 71); plan basic |

### Catálogo en configuración (`--launch-profile customer-hosted`)

En la pantalla de entrada, toca "Show customer-hosted tenants".

| Organización | `new_cash_close` | `ai_chat` | Por qué |
| --- | --- | --- | --- |
| 8001 Downtown Branch | encendido | apagado | Encendido por defecto |
| 8002 Airport Branch | apagado | apagado | Excepción en false |

## Probar un cambio en vivo

Con la app abierta como Corner Store (4100):

```bash
docker compose exec postgres psql -U postgres -d catalog
```

```sql
select set_config('app.user_id', 'tu-correo@empresa.com', false);
select catalog.flag_override('new_cash_close', 4100, true, 'Prueba');
```

En 10 segundos o menos la API ya responde el cierre nuevo para 4100. La pantalla lo muestra al tocar "Request /me/context again".

```sql
select catalog.flag_kill('new_cash_close');                       -- apagado para todos
select catalog.set_tenant_status(4100, 'suspended');              -- 4100 recibe 403
select * from catalog.audit_log order by id desc limit 5;         -- quién hizo qué
```

## Probar el aislamiento en la base

```bash
docker compose exec postgres psql -U app_business -d business_shared
```

```sql
select count(*) from sales;                               -- 0: sin organización, RLS no devuelve nada
select set_config('app.tenant_id', '5617', false);
select * from sales;                                      -- solo las de 5617
insert into sales (tenant_id, description, amount)
values (4100, 'x', 1);                                    -- error: viola la política de RLS
```
