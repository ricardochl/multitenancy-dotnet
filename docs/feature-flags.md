# Feature flags

Los flags permiten **desplegar a todos con una función apagada** y encenderla después por grupos, sin volver a desplegar. Si algo falla, se apaga en segundos.

## Dónde viven

En la base de catálogo, junto a las organizaciones:

| Tabla | Qué guarda |
| --- | --- |
| `catalog.feature_flags` | Definición: clave, valor por defecto, porcentaje, niveles, planes, apagado de emergencia, dueño y fecha de retiro. |
| `catalog.feature_flag_overrides` | Excepciones por organización (encendido o apagado forzado). |

Cada cambio sube `catalog.version` y queda en `catalog.audit_log` con quién lo hizo. Las APIs toman el cambio en `RefreshIntervalSeconds` o menos.

En el nivel 4, los flags se definen en la configuración (ver [niveles.md](niveles.md)).

## Cómo se evalúa

En memoria, en este orden. La primera regla que aplica decide:

1. **Apagado de emergencia** (`kill_switch`): apagado para todos.
2. **Excepción de la organización**: lo que diga `feature_flag_overrides`.
3. **Nivel o plan**: encendido si el nivel o el plan de la organización está en la lista.
4. **Porcentaje**: encendido si la cubeta de la organización es menor que el porcentaje.
5. **Valor por defecto** (`default_on`).

Un flag que no existe es `false`.

### El porcentaje es estable

La cubeta es `SHA-256("{flag}:{tenantId}") mod 100`. Siempre da el mismo número para la misma organización y el mismo flag, así que:
- todos los usuarios de una organización ven lo mismo;
- subir de 10 % a 30 % mantiene encendidas a las del 10 %;
- cada flag reparte distinto, así que no son siempre las mismas organizaciones las que prueban todo.

Nunca se usa `string.GetHashCode()`: en .NET cambia entre procesos.

## Administrarlos

Mientras no haya pantalla interna, con funciones SQL. Cada cambio queda auditado:

```sql
select set_config('app.user_id', 'tu-correo@empresa.com', false);   -- quién hace el cambio

select catalog.flag_create('new_cash_close', 'Nuevo cierre de caja', 'pos-team', '2027-03-31');
select catalog.flag_override('new_cash_close', 5617, true, 'Piloto');
select catalog.flag_set_percentage('new_cash_close', 10::smallint);
select catalog.flag_set_targets('new_cash_close', '{3,4}'::smallint[], '{pro}'::text[]);
select catalog.flag_remove_override('new_cash_close', 5617);

select catalog.flag_kill('new_cash_close');      -- apagado de emergencia
select catalog.flag_restore('new_cash_close');
```

Una pantalla interna, cuando exista, llama a estas mismas funciones.

## Un lanzamiento típico

1. Se despliega el código con `new_cash_close` creado y apagado.
2. `flag_override` para 2 o 3 organizaciones piloto.
3. Si va bien: 10 %, luego 50 %, luego 100 % con `flag_set_percentage`.
4. Si algo falla: `flag_kill`. En `RefreshIntervalSeconds` o menos, todas las APIs vuelven al comportamiento anterior.
5. Con el 100 % estable: se borra el flag y el código viejo.

## En el código

```csharp
if (flags.IsEnabled("new_cash_close", tenant))
    return await newFlow.RunAsync();
return await currentFlow.RunAsync();
```

El backend **siempre** valida, aunque el frontend ya haya ocultado el botón.

## En el frontend

El frontend no evalúa reglas. Recibe el resultado en `GET /me/context`:

```json
{ "tenantId": 5617, "name": "Fogon Grill", "tier": 1, "plan": "pro", "apiUrl": "...",
  "flags": { "new_cash_close": true, "ai_chat": true } }
```

Ver [frontend.md](frontend.md).

## Cambiar de proveedor

Todo pasa por `IFeatureFlags`. Para usar otro proveedor (por ejemplo PostHog), se registra otra implementación después de `AddMultiTenancy`:

```csharp
builder.Services.AddSingleton<IFeatureFlags, PostHogFeatureFlags>();
```

Las APIs, `/me/context` y el frontend no cambian.

## Buenas prácticas

- Clave en `snake_case`, descriptiva: `new_cash_close`, no `flag1`.
- Siempre con dueño y fecha de retiro. Un flag que se queda para siempre es deuda.
- Un flag por función, no por pantalla.
- No usar flags para permisos de usuario: para eso están los roles.
