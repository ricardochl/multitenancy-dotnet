# Ejecutar el ejemplo

## Requisitos

- Docker
- .NET SDK 10
- Node.js 22

## 1. Bases de datos

```bash
docker compose up -d
```

Crea cuatro bases y aplica los scripts de `db/`:

| Base | Para qué |
| --- | --- |
| `catalog` | Organizaciones, bases y flags |
| `business_shared` | Base compartida (nivel 1) |
| `business_dedicated_7001` | Base dedicada de Restaurant Group (nivel 2) |
| `business_customer_hosted` | Base del despliegue operado por el cliente (nivel 4) |

## 2. API

```bash
cd samples/Api
dotnet run                                   # niveles 1 y 2, catálogo en base de datos
dotnet run --launch-profile customer-hosted  # nivel 4, catálogo en configuración
```

## 3. Frontend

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
