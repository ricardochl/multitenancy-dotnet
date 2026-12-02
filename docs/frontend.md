# Frontend

El frontend no sabe de catálogos, reglas ni proveedores de flags. Solo pide **`GET /me/context`** y usa lo que recibe.

```json
{
  "tenantId": 5617,
  "name": "Fogon Grill",
  "tier": 1,
  "plan": "pro",
  "apiUrl": "http://localhost:5080",
  "flags": { "new_cash_close": true, "ai_chat": true }
}
```

## Cuándo pedirlo

- Al iniciar sesión.
- Al cambiar de organización (usuarios con varias).
- Cada 5 minutos mientras la app está abierta.
- Cuando la app vuelve a primer plano.

Se guarda en memoria (un *signal*), no en `localStorage`. Si la página se recarga, se vuelve a pedir.

## Las tres piezas del ejemplo (Angular 22)

| Archivo | Qué hace |
| --- | --- |
| [`core/feature-flags.ts`](../samples/web/src/app/core/feature-flags.ts) | Servicio `FeatureFlags`: pide `/me/context`, guarda el resultado y lo refresca. `isEnabled(key)` responde `true` solo si el backend dijo `true`. |
| [`core/if-flag.ts`](../samples/web/src/app/core/if-flag.ts) | Directiva `*ifFlag="'new_cash_close'"` para mostrar u ocultar, y `flagGuard('ai_chat')` para bloquear rutas. |
| [`core/auth.ts`](../samples/web/src/app/core/auth.ts) | Interceptor que agrega el token a cada llamada. |

```html
<button *ifFlag="'new_cash_close'">Cerrar caja (nuevo)</button>
```

```ts
{ path: 'ai-chat', component: AiChat, canMatch: [flagGuard('ai_chat')] }
```

## `apiUrl`

Una organización de nivel 3 o 4 vive en otra infraestructura. `apiUrl` dice a qué API debe hablar el frontend. En el ejemplo es fija; en una app real, el login la obtiene antes de pedir la contraseña y un interceptor reemplaza el prefijo de cada llamada.

## Qué no hace el frontend

- No lee la organización ni los flags del token.
- No habla con el catálogo ni con un proveedor de flags.
- No evalúa reglas.
- No es la última palabra: ocultar un botón es experiencia de usuario. El backend siempre vuelve a validar.
