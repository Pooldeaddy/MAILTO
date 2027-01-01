# Registrar Mailto en Google y Microsoft

Se hace una sola vez por organización. Los identificadores se pueden escribir en la app (**Ajustes › Avanzado** en Mac, **Configuración › Avanzado** en Windows) o incluir al compilar.

Los nombres de los menús pueden variar: Google y Microsoft los cambian a menudo.

## Microsoft (Outlook, Hotmail y Microsoft 365)

1. Entra en [entra.microsoft.com](https://entra.microsoft.com) › **Registros de aplicaciones** › **Nuevo registro**.
2. Tipos de cuenta: **cualquier directorio organizativo y cuentas personales de Microsoft**. Sin esta opción, Hotmail no funciona.
3. URI de redirección: plataforma **Cliente público/nativo (móvil y escritorio)**, valor `http://localhost`.
4. En **Autenticación**, activa **Permitir flujos de clientes públicos**.
5. En **Permisos de API** › **Microsoft Graph** › **Permisos delegados**, añade `IMAP.AccessAsUser.All`, `SMTP.Send`, `offline_access`, `openid`, `email` y `profile`.
6. Copia el **Id. de aplicación (cliente)**. No hace falta secreto.

En cuentas de empresa, el administrador puede tener que aprobar la aplicación, y el buzón debe tener activados **IMAP** y **SMTP autenticado**. En Outlook.com, activa IMAP en Configuración › Reenvío e IMAP.

## Google (Gmail y Google Workspace)

1. En [console.cloud.google.com](https://console.cloud.google.com), crea un proyecto y activa **Gmail API**.
2. Configura la pantalla de consentimiento (**Google Auth Platform**) y añade el permiso `https://mail.google.com/`.
3. En **Clientes**, crea uno de tipo **Aplicación de escritorio** y copia el identificador y el secreto.

Según quién vaya a usarla:

| Uso | Público | Consecuencia |
|---|---|---|
| Tu empresa, con Google Workspace | **Interno** | Funciona sin verificación |
| Pruebas con cuentas de Gmail | **Externo**, en pruebas | Hay que dar de alta cada cuenta, y la sesión caduca a los 7 días |
| Distribución pública | **Externo**, en producción | Google exige verificar la app, porque ese permiso es restringido |

**Sin registro:** en Gmail personal, activa la verificación en dos pasos, crea una contraseña en [myaccount.google.com/apppasswords](https://myaccount.google.com/apppasswords) y elige «Contraseña de aplicación» al añadir la cuenta.

## Incluirlos al compilar

- **Mac:** `MAILTO_GOOGLE_CLIENT_ID`, `MAILTO_GOOGLE_CLIENT_SECRET` y `MAILTO_MICROSOFT_CLIENT_ID` en `mac/project.yml`.
- **Windows:** `dotnet publish … -p:MailtoGoogleClientId=… -p:MailtoGoogleClientSecret=… -p:MailtoMicrosoftClientId=…`

Lo que se escribe en la app tiene prioridad sobre lo incluido al compilar.
