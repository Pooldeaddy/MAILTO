# Mailto

Cliente de correo nativo para Mac y Windows. Dos aplicaciones independientes que comparten diseño, funciones y catálogo de proveedores.

| | Mac | Windows |
|---|---|---|
| Lenguaje | Swift 6 | C# (.NET 10) |
| Interfaz | SwiftUI y AppKit | WinUI 3 (Windows App SDK) |
| Requisitos | macOS 15 o posterior | Windows 10 2004 o posterior, con WebView2 |
| Código | [`mac/`](mac) | [`windows/`](windows) |

## Funciones

- **Cuentas:** Gmail y Google Workspace, Outlook, Hotmail, Microsoft 365, iCloud, Yahoo, AOL, Zoho, IONOS y cualquier servidor IMAP/SMTP. La configuración se detecta a partir de la dirección.
- **Bandeja:** unificada o por cuenta, conversaciones, buzones inteligentes, filtros rápidos, fijar, destacar, posponer y deshacer. «Todas las bandejas» y «Enviados» se despliegan para ver los de cada cuenta.
- **Carpetas favoritas**, de cualquier cuenta, en la primera sección de la barra lateral.
- **Orden de los buzones** a tu gusto: arrástralos en la barra lateral, por su encabezado o dentro de «Todas las bandejas», o usa «Subir buzón» y «Bajar buzón» con el botón derecho. El orden es el mismo en todas partes.
- **Mover sin buscar:** a partir del segundo mensaje que se lleva a una misma carpeta, el menú la propone directamente.
- **Almacén local:** carpetas que solo existen en el equipo. Al mover correo a ellas se guarda entero, con adjuntos, y se borra del servidor para liberar espacio. Se pueden exportar e importar en `.mbox` (Mail, Thunderbird y otros) y admiten `.eml`.
- **Agenda** de contactos, con importación y exportación en vCard y CSV.
- **Avisos** con sonido a elegir, propio o de la app, y distinto para cada buzón.
- **Teclado:** además de los atajos habituales, una sola tecla para casi todo (N nuevo, R responder, A archivar, Supr eliminar…). Se cambian en los ajustes y no actúan mientras se escribe.
- **Orden:** por fecha, remitente, destinatario, asunto, tamaño, no leídos, destacados, adjuntos o cuenta; con grupos, no leídos arriba y un orden propio para cada carpeta.
- **Aspecto:** tarjetas o columnas, tres densidades, vista previa de 0 a 4 líneas, panel de lectura a la derecha, debajo u oculto, tema y color de acento.
- **Primer arranque:** un asistente enseña lo principal, deja elegir el aspecto y ayuda a añadir la primera cuenta. Se vuelve a abrir desde Ayuda en el Mac y desde Configuración → General en Windows.
- **Recibir:** un botón junto al de redactar busca correo nuevo al momento, gira mientras busca y confirma cuando está todo al día (⇧⌘N en el Mac, F5 en Windows).
- **Movimiento:** el mensaje nuevo entra desde debajo de la pantalla y, al enviarlo, despega hacia arriba. El resto son transiciones cortas. Todo sigue el ajuste del sistema para reducirlas («Reducir movimiento» en macOS, «Efectos de animación» en Windows).
- **Redacción:** formato, imágenes, adjuntos, firmas (varias, con editor visual, imágenes y HTML, a elegir por cuenta), alias, plantillas, envío programado (con hora a medida, y cambiarla o cancelarlo desde la bandeja de salida), deshacer envío y aviso de adjunto olvidado. Al cerrar un mensaje a medias, pregunta si guardarlo en Borradores o descartarlo.
- **Búsqueda:** instantánea en el equipo y ampliable al servidor. Admite `de:`, `para:`, `asunto:`, `tiene:adjunto`, `es:noleido`, `antes:`, `después:`.
- **Reglas** que ordenan el correo al llegar.
- **Privacidad:** imágenes externas bloqueadas, correos sin scripts, contraseñas en el llavero de macOS o cifradas con DPAPI en Windows.

## Compilar

**Mac** (Xcode y `brew install xcodegen`):

```bash
mac/build.sh Release
```

**Windows** ([SDK de .NET 10](https://dotnet.microsoft.com/download)), en PowerShell:

```powershell
windows\publicar.ps1 x64
```

Deja una carpeta autónoma en `windows\publicado\win-x64`. Para equipos ARM, usa `ARM64`.

Con `--demo`, las dos apps se abren con correo de ejemplo, sin red y sin tocar tus datos.

## Antes de usar Outlook, Hotmail, Microsoft 365 o Gmail

Microsoft y Google exigen registrar la aplicación una vez: [docs/OAUTH.md](docs/OAUTH.md). Gmail también funciona sin registro, con una contraseña de aplicación.

## Límites conocidos

- Microsoft 365 solo funciona si la empresa permite IMAP y SMTP autenticado. No se usa Exchange (EWS), que Microsoft retira.
- Los envíos programados y los mensajes pospuestos necesitan la app abierta.
- Fijar, posponer, la agenda y las carpetas favoritas se guardan en cada equipo; no se sincronizan.
- Los mensajes de las carpetas locales solo están en ese equipo: conviene exportar una copia de vez en cuando.
- No lee archivos `.pst` de Outlook. Para traer ese correo hay que convertirlo antes a `.mbox`.
- No incluye calendario ni cifrado S/MIME o PGP.

Para trabajar en el código: [docs/DESARROLLO.md](docs/DESARROLLO.md).

Para generar el DMG firmado y notarizado: [docs/DISTRIBUIR.md](docs/DISTRIBUIR.md).
