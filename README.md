# SalsaNOW Boosteroid (V2.0.0)

Adaptacion de [SalsaNOW](https://github.com/SalsaNOW/SalsaNOW) de dpadGuy para **Boosteroid**, basada en el fork viejo de [zortos293](https://github.com/zortos293/SalsaNOW-Boosteroid) y actualizada para que vuelva a funcionar.

## Por que ya no servia el viejo

El fork viejo descargaba `https://files.zortos.me/bdjson/directory.json` al arrancar. Esa URL hoy devuelve **404**, asi que SalsaNOW cerraba antes de hacer nada.

Esta version ya no depende de ese JSON y ademas incorpora los pasos que usa el metodo actual de Boosteroid (el que se ve en tutorials de 2026):

- Elige sola una carpeta de datos escribible (`I:\Apps\SalsaNOW` si existe, si no `SalsaNOWData` junto al exe, luego `C:\Users\user\SalsaNOW`, `%LOCALAPPDATA%\SalsaNOW` o `%TEMP%\SalsaNOW`).
- Suspende `filebeat.exe`, `qemu-ga.exe` y `tvnserver.exe`.
- Cierra todos los handles de `LaunchersHelper.exe` y `filebeat.exe`.
- Borra `C:\Users\user\boosteroid-experience`, `C:\Users\user\boosteroid-conf` y `C:\ProgramData\filebeat` (con fallback a `rd /s /q`).
- Borra las carpetas de Group Policy, ejecuta `gpupdate /force` y corrige las entradas `Shell` y `Userinit` de Winlogon (HKCU y HKLM).
- Reinicia `explorer.exe`, fuerza la barra de tareas visible y pone el fondo de Boosteroid.
- Usa `appsV2.json` y si falla cae a `apps.json`.
- Fusiona `apps-boosteroid.json` (junto al exe o en la carpeta de datos) para que puedas agregar/cambiar apps.
- Agrega `User-Agent` a las descargas (evita 403), errores por app sin tumbar las demas, instancia unica y deteccion mas flexible de Boosteroid.
- El exe se compila como **un solo archivo** (Newtonsoft.Json va embebido).

## Compilar

Necesitas Windows con .NET Framework 4.x (viene con Windows 10/11). No hace falta Visual Studio.

```powershell
powershell -NoProfile -ExecutionPolicy Bypass -File .\build.ps1
```

o doble clic en `build.bat`.

Salida:

```
dist\SalsaNOW.exe
dist\apps-boosteroid.json
```

El script descarga Roslyn (`csc.exe`) y `Newtonsoft.Json.dll` desde NuGet la primera vez.

## Instalar en Boosteroid (sin cr4ckr)

En GeForce NOW, `cr4ckr` era solo un **juego host** pequeno: se descargaba SalsaNOW.exe con el navegador del overlay de Steam y se sobrescribia `CutieCafe.Cr4ckr.exe` con SalsaNOW.exe. Boosteroid no tiene `cr4ckr` en su catalogo, pero **no lo necesitas**: puedes usar cualquier juego pequeno de la seccion **Install & Play** como host.

### 1. Elige un juego host

En Boosteroid busca un juego gratis/pequeno de Steam que este en **Install & Play** (coleccion `Install`). Ejemplos que siguen en el catalogo:

- Brawlhalla (Steam) - gratis
- Stumble Guys (Steam) - gratis
- Trackmania (Steam) - gratis
- Resident Evil 4 Chainsaw Demo (Steam) - gratis
- Detroit: Become Human Demo / Heavy Rain Demo / Beyond: Two Souls Demo (Steam) - gratis

Evita juegos con anti-cheat de kernel o que Boosteroid arranque mediante un launcher intermedio. Un juego gratis y simple es lo ideal.

Haz clic en **Install & Play**, espera a que instale y entra una vez para que se cree la carpeta del juego.

### 2. Sube tu SalsaNOW.exe a una URL accesible

El Boosteroid remoto tiene que poder descargar **tu** `dist\SalsaNOW.exe`. Subelo a GitHub Releases, a un host directo, etc. (No uses `https://salsa.salsanowfiles.work/` porque ese es el SalsaNOW oficial de GFN y busca `C:\Asgard`.)

### 3. Descarga SalsaNOW.exe dentro de la sesion

Dentro del juego host:

1. Pulsa **Shift + Tab** para abrir el overlay de Steam.
2. Abre el **navegador web** del overlay.
3. Ve a la URL de tu `SalsaNOW.exe` y descargalo.
4. En el dialogo **Guardar como**, guardalo en la carpeta del juego host:

```
C:\Program Files (x86)\Steam\steamapps\common\<NombreDelJuego>\
```

### 4. Sustituye el exe del juego host

En esa misma carpeta, localiza el `.exe` que Boosteroid ejecuta cuando le das a **Play** (por ejemplo `Brawlhalla.exe`).

- Renombra el exe original a `Brawlhalla.exe.bak` (o guardalo en otro sitio).
- Copia/renombra `SalsaNOW.exe` a ese mismo nombre: `Brawlhalla.exe`.

Si no sabes cual es el exe correcto, abre **Propiedades del juego -> Archivos instalados -> Examinar** en Boosteroid y mira que ejecutable hay en la carpeta.

### 5. Cierra la sesion y vuelve a entrar

1. Sal del juego correctamente (overlay de Steam -> **Exit Game**).
2. Espera a que la sesion se cierre.
3. Inicia una sesion nueva con el mismo juego host y pulsa **Play**.

Boosteroid ejecutara `Brawlhalla.exe`, que ahora es SalsaNOW.exe. SalsaNOW cerrara los handles de `LaunchersHelper`, limpiara el log, reiniciara el explorer con la barra visible, pondra el fondo de Boosteroid y descargara las apps (Waterfox, 7-Zip, Notepad++, Explorer++, System Informer, PeaZip, FDM) en la carpeta de datos.

El log queda en `SalsaNOW.log` dentro de la carpeta de datos.

## Opciones de linea de comandos

```
SalsaNOW.exe [--force] [--dir <carpeta>] [--apps-json <archivo.json>]
             [--no-explorer] [--no-apps] [--keep-console]
```

- `--force` / `-f`: ejecutar aunque no detecte Boosteroid (util para probar en tu PC, ojo: reinicia explorer).
- `--dir` / `-d`: forzar carpeta de datos.
- `--apps-json` / `-a`: JSON extra de apps (se fusiona con las demas listas).
- `--no-explorer`: no tocar explorer/barra/fondo.
- `--no-apps`: no descargar apps.
- `--keep-console`: no ocultar la consola.

Tambien puedes crear `StartupBatch.bat` en la carpeta de datos; se ejecuta al final del arranque.

## Notas

- Si Boosteroid repara/actualiza el juego host y restaura su exe original, tendras que volver a sustituirlo por SalsaNOW.exe.
- La carpeta de datos por defecto es `SalsaNOWData` junto al exe del juego host, para que persista con la instalacion del juego. Si `I:\` existe y es escribible, usa `I:\Apps\SalsaNOW`.
- Esto puede ir contra los terminos de Boosteroid; usalo bajo tu propio riesgo.
