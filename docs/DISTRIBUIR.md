# Distribuir Mailto para Mac

```bash
mac/distribuir.sh
```

Compila para Apple Silicon e Intel, firma con Developer ID, notariza y grapa la app y el DMG, y comprueba el resultado. Deja `mac/build/distribucion/Mailto-<versión>.dmg`.

## Una sola vez: credencial de notarización

Crea una contraseña de aplicación en <https://account.apple.com> (Inicio de sesión y seguridad › Contraseñas de apps) y guárdala en el llavero. La orden pide el Apple ID y la contraseña sin que queden en el historial:

```bash
xcrun notarytool store-credentials mailto-notary --team-id 39A739K44P
```

Para usar otro perfil ya guardado: `MAILTO_NOTARY_PROFILE=nombre mac/distribuir.sh`.

## Cada versión

1. Sube `MARKETING_VERSION` (la visible) y `CURRENT_PROJECT_VERSION` (el número de compilación) en `mac/project.yml`.
2. Ejecuta `mac/distribuir.sh`.
3. Prueba el DMG en un Mac que no sea el de desarrollo y con Gatekeeper activado.

Sin notarizar, para ver solo el resultado: `mac/distribuir.sh --sin-notarizar`. Ese DMG no sirve para repartir: macOS lo bloquea en otros equipos.

## Si Apple la rechaza

El script muestra el informe de Apple, con el archivo y el motivo. La respuesta completa queda en `mac/build/distribucion/notarizacion-*.json`.
