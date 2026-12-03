# Nivel 2 · Base dedicada

Una organización grande o con respaldos propios. Usa **la misma API** y la misma infraestructura del nivel 1, pero su base de negocio es otra. Para la aplicación es transparente: el catálogo dice qué base usar.

El despliegue es el mismo del [nivel 1](tier-1-shared.md): misma fuente de catálogo (`Database`) y mismos ids (`CatalogSequence`). Esta guía cubre solo lo que cambia.

## 1. Crear la base

```bash
createdb negocio_7001
for f in db/business/*.sql; do psql "$NEGOCIO_7001_ADMIN" -v ON_ERROR_STOP=1 -f "$f"; done
```

Misma estructura y mismas políticas RLS que la compartida. Usa el rol `app_business`.

## 2. Configuración de la API

Solo se agrega la cadena de conexión (en secretos). El catálogo guarda el **nombre** de la cadena, nunca la contraseña:

```json
"ConnectionStrings": {
  "BusinessDedicated7001": "Host=...;Database=negocio_7001;Username=app_business;Password=..."
}
```

## 3. Registrar la base y la organización

```sql
insert into catalog.databases (database_id, cell_id, description, write_connection_name, read_connection_name)
values ('dedicated_7001', 'central', 'Base dedicada de Restaurant Group', 'BusinessDedicated7001', null);

-- una organización nueva: su id sale del allocator
insert into catalog.tenants (tenant_id, name, tier, database_id, plan)
values (:id, 'Restaurant Group', 2, 'dedicated_7001', 'pro');
```

## 4. Mover una organización de la base compartida a una dedicada

El **id no cambia**: ni el token, ni las llaves, ni los flags. Solo cambia dónde viven sus datos.

1. Crea y prepara la base dedicada (pasos 1 a 3, sin la fila de la organización).
2. Pon la organización en `migrating`: queda de solo lectura (las escrituras reciben 423).
   ```sql
   update catalog.tenants set status = 'migrating' where tenant_id = :id;
   ```
3. Copia sus filas (`where tenant_id = :id`) a la base nueva y verifica conteos.
4. Apunta la organización a la nueva base y reactívala:
   ```sql
   update catalog.tenants set database_id = 'dedicated_7001', tier = 2, status = 'active' where tenant_id = :id;
   ```
5. Cuando todo esté verificado, borra sus filas de la base compartida.

Las APIs lo ven en el siguiente refresco del catálogo. Si algo falla antes del paso 4, vuelve a `active` y no se perdió nada.

## Verificación

- Una petición de esa organización abre la base nueva (los logs llevan `DatabaseId`).
- `select count(*) from sales` en la base nueva coincide con lo copiado.
- La organización no aparece en la base compartida tras el paso 5.

## Conexión a la base de datos

Cada base dedicada tiene **su propia cuenta de servicio**, con contraseña propia: si una se filtra, solo queda expuesta esa base.

1. **Crea el rol al crear la base**, el mismo `app_business` de la compartida: `select`, `insert`, `update` y `delete` en las tablas de negocio, sin `BYPASSRLS` y sin ser dueño. El dueño del esquema es el rol de migraciones (`yalo_migrator`).
2. **Guarda la contraseña en el gestor de secretos de Yalo**, un secreto por base (por ejemplo `yalo/prod/business-7001`), nunca en el archivo de configuración ni en el catálogo.
3. **Exponla a la API** como `ConnectionStrings:BusinessDedicated7001`. La librería lee la configuración en cada conexión, así que con un proveedor que recargue (por ejemplo, el de AWS Secrets Manager) una base nueva no exige reiniciar la API. Rotar la contraseña es cambiar el secreto.
4. **Registra el nombre** en `catalog.databases` (`write_connection_name`, y `read_connection_name` si hay réplica). El catálogo guarda el nombre, no la contraseña.

Con muchas bases dedicadas:

- **Pools:** Npgsql abre un pool por cadena. Usa un `Maximum Pool Size` pequeño por base y revisa que la suma de bases por instancias de API no pase el límite de conexiones de la instancia de base de datos.
- La cadena no puede usar `Multiplexing` ni `No Reset On Close` (la librería la rechaza), y PgBouncer en modo transacción no está permitido. Si usas RDS Proxy, pruébalo antes. Ver [security.md](../security.md).
- Sin contraseñas almacenadas: la autenticación IAM de Aurora evita guardarlas y rotarlas, pero la librería todavía no la trae integrada; se agrega con tu propia implementación de `IConnectionStringProvider`. Ver [auth.md](../auth.md).
