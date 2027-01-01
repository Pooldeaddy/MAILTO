# Desarrollo

## Estructura

```
shared/providers.json        Servidores y acceso de cada proveedor (lo usan las dos apps)
shared/contraste.js          Hace legibles los correos con letra oscura en modo oscuro (lo usan las dos apps)
shared/servidor-pruebas/     IMAP y SMTP locales para las pruebas
mac/MailCore/                Motor: IMAP, SMTP, MIME, OAuth, base local, reglas
mac/App/                     Interfaz SwiftUI
windows/src/Mailto.Core/     Motor, y en Presentation/ el estado y las acciones de la interfaz
windows/src/Mailto.App/      Interfaz WinUI 3
docs/make-icon.swift         Genera el icono de Mac y el circular de Windows
```

`Mailto.Core` no depende de Windows, así que se prueba también en Mac y Linux. En `Mailto.App`, `App.xaml` solo contiene recursos y estilos; las ventanas están en C#.

## Pruebas

```bash
swift test --package-path mac/MailCore
```

```bash
dotnet test windows/tests/Mailto.Core.Tests
```

Las de integración se omiten salvo que haya un servidor. Arráncalo en otra terminal y exporta la variable que indica:

```bash
shared/servidor-pruebas/iniciar.sh
```

- `MAILTO_TEST_SERVER`: carpeta donde el SMTP deja lo recibido.
- `MAILTO_TEST_PUBLIC=1`: comprueba además la conexión segura con los servidores reales de cada proveedor, sin iniciar sesión.

`MAILTO_PREVIEW=carpeta` guarda las páginas de lectura y redacción de Windows para verlas en Chrome o Edge.

## Sonidos y salida del DMG

Los sonidos de los avisos están en `shared/sounds` y se generan con `docs/make-sounds.py`.

`MAILTO_SALIDA=<carpeta> mac/distribuir.sh` deja el DMG en otra carpeta, para no borrar la app si se está usando desde `mac/build/distribucion`.

## La app de Windows desde un Mac

`dotnet build windows/src/Mailto.App` compila todo el C# contra WinUI y detecta errores de tipos, pero no genera una app utilizable: las herramientas de XAML y recursos solo existen para Windows. No detecta errores de ejecución, como un estilo inexistente. Para eso, `.github/workflows/windows.yml` abre la app con `--demo` en un Windows real y guarda una captura.

Al publicar, `Mailto.pri` debe estar junto a `Mailto.exe`: contiene `App.xaml`, y sin él la app no arranca. Lo garantiza `EnableMsixTooling` en el proyecto.

Los errores de ejecución se anotan en `%LOCALAPPDATA%\Mailto\errores.log`.
