# Nexus para AVEVA E3D

Nexus deja que Claude (Claude Code) lea y, si tú lo permites, cambie el modelo de una sesión de E3D abierta: tu propio
E3D con ventana o una sesión en segundo plano que abre Nexus.

El paquete trae:

| Carpeta | Qué es |
|---|---|
| `app\` | La ventana de Nexus (`NexusApp.exe`): sesiones abiertas, activar Nexus, permiso de edición, proyectos y contraseñas. |
| `manager\` | `nexus.exe`: el programa que Claude Code arranca para hablar con E3D (servidor MCP). |
| `addin\` | El add-in de E3D (`AVEVA_Nexux_Addin.dll` y `Newtonsoft.Json.dll`) y dos XML de ejemplo, para quien administra el proyecto. |
| `claude-plugin\` | El plugin de Claude Code: el servidor MCP y las skills (sesiones, consultas, edición segura, PML, auditoría, catálogo). |
| `runtime\` | Scripts de arranque de sesiones en segundo plano y la lista de proyectos de partida. |
| `install.ps1`, `uninstall.ps1` | Instalar y desinstalar. |

## Requisitos

- Windows 10 u 11 de 64 bits. No hace falta instalar .NET: va dentro del paquete.
- AVEVA E3D 3.1 instalado (para las sesiones en segundo plano) y acceso a los ficheros de arranque del proyecto.
- Claude Code instalado (`claude` en el PATH) para usar Nexus desde Claude. Si aún no lo tienes, el instalador te
  dice qué ejecutar después.
- Que el add-in esté cargado en E3D. Eso lo decide y lo hace quien administra el proyecto (ver más abajo).

No hace falta ser administrador del PC.

## Instalar

1. Descomprime el zip en cualquier carpeta (por ejemplo, Descargas).
2. Cierra Claude Code y la ventana de Nexus si los tienes abiertos.
3. En esa carpeta, abre PowerShell y ejecuta:

   ```powershell
   powershell -ExecutionPolicy Bypass -File .\install.ps1
   ```

   Para ver qué haría sin cambiar nada, añade `-WhatIf`.

El instalador:

- copia el programa en `%LOCALAPPDATA%\Programs\Nexus`;
- prepara la carpeta de ejecución en `%LOCALAPPDATA%\Programs\Nexus\runtime` (si ya tenías una configurada, usa la tuya);
- añade `...\Nexus\manager` a tu PATH de usuario, para que Claude Code encuentre `nexus`;
- instala el plugin `nexus` en Claude Code;
- crea el acceso directo **Nexus** en el menú Inicio.

No toca E3D, ni los ficheros del proyecto, ni `setuser.bat`, ni `CAF_ADDINS_PATH`.

Al acabar, **reinicia Claude Code** (ciérralo del todo) para que lea el PATH y el plugin.

## Primeros pasos

1. Abre **Nexus** desde el menú Inicio.
2. Pulsa **Proyectos y contraseñas…**.
   - Si el paquete traía la lista de proyectos de la organización, ya los verás. Si no, añádelos:
     - **Nuevo**, escribe el código del proyecto, la MDB, el módulo y el usuario, y en *Arranque de E3D* elige el
       icono de E3D con el que abres ese proyecto: rellena el fichero de arranque (init) y `mon.exe`;
     - o, con el proyecto abierto en E3D, selecciónalo en la ventana principal y pulsa **Guardar como proyecto…**.
   - Debajo del arranque verás si ese init sirve para el proyecto (verde), si falta algo (naranja) o si no lo abre (rojo).
   - **Guardar contraseña…** guarda la contraseña de E3D en el Administrador de credenciales de Windows. Nunca se
     escribe en un fichero.
3. Abre E3D como siempre. Cuando termine de cargar, aparece en la lista: selecciónalo y pulsa **Activar Nexus aquí**.
   Empieza en solo lectura; **Permitir edición** deja que Claude cambie el modelo (guardar sigue siendo aparte).
4. Para una sesión sin ventana, elige el proyecto abajo y pulsa **Abrir sesión en segundo plano**.

## El add-in en E3D (para quien administra el proyecto)

E3D carga el add-in al arrancar si lo encuentra en una lista `*Addins.xml` de alguna carpeta de `CAF_ADDINS_PATH`.
Cada proyecto lo hace a su manera; por ejemplo:

1. Copia `addin\<versión>\` (las dos DLL) a una carpeta que lean todos los usuarios.
2. Copia `addin\DesignNexusAddins.xml` (y `ParagonNexusAddins.xml` si se usa Paragon) a una carpeta de
   `CAF_ADDINS_PATH` y cambia `CARPETA_DEL_ADDIN` por la carpeta del paso 1 (la ruta acaba en `AVEVA_Nexux_Addin`,
   sin `.dll`).
3. Los E3D que se abran a partir de entonces cargan Nexus.

Otras opciones:

- **Solo para un usuario:** en *Proyectos y contraseñas*, **Instalar add-in** lo registra para ese proyecto si su
  `CAF_ADDINS_PATH` tiene una carpeta local del usuario. **Quitar add-in** lo deshace.
- **En un E3D ya abierto, sin reiniciarlo:** **Cargar en un E3D abierto…** copia unas líneas de PML; pégalas en la
  ventana de comandos de ese E3D. Dura hasta que lo cierres.

Las sesiones en segundo plano no necesitan nada de esto: cargan el add-in de la carpeta de ejecución.

## Usarlo desde Claude Code

- En Claude Code, `/mcp` debe mostrar `plugin:nexus:nexus` conectado, y al escribir `/nexus:` salen las skills.
- Pídeselo en lenguaje normal, por ejemplo:
  - «Con Nexus, dime qué sesiones de E3D hay abiertas.»
  - «En mi sesión de Design, cuenta las tuberías de la zona /MI-ZONA y dime si alguna rama está sin conectar.»
  - «Haz una auditoría de calidad de la zona /MI-ZONA y expórtala a Excel.»
- Claude solo cambia el modelo si en la ventana has pulsado **Permitir edición**, y para guardar te lo pide.

## Actualizar

Descomprime el paquete nuevo y vuelve a ejecutar `install.ps1` (con Claude Code y la ventana cerrados). Tus
proyectos, contraseñas y carpeta de ejecución se conservan; el add-in nuevo se añade a la carpeta de ejecución para
las sesiones en segundo plano. El add-in de E3D lo actualiza quien administra el proyecto, igual que la primera vez.

## Desinstalar

```powershell
powershell -ExecutionPolicy Bypass -File "$env:LOCALAPPDATA\Programs\Nexus\uninstall.ps1"
```

Quita el programa, el PATH, el plugin de Claude Code y el acceso directo. Conserva la carpeta de ejecución con tus
proyectos (bórrala con `-RemoveRuntime`) y las contraseñas guardadas en Windows. Lo que haya hecho el
administrador en E3D no se toca.
