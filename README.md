<img src="src/VoiceToHotkey/Assets/app_icon.png" width="84" align="left" alt="VoiceToHotkey Icon" />

# VoiceToHotkey 🎮🎙️

Aplicación nativa para **Windows (64 bits)** escrita en **C# / .NET 10 + WPF** pensada para **videojuegos (MMORPG / RPG / FPS) y productividad**. Escucha comandos de voz **100% offline** en **Español e Inglés** y envía **Hardware Scan Codes** reales (`Win32 SendInput`) hacia cualquier juego o aplicación activa.

[![Apoyar en Ko-fi](https://ko-fi.com/img/githubbutton_sm.svg)](https://ko-fi.com/sebzduran)

<br clear="left"/>

![Interfaz de VoiceToHotkey](docs/screenshot.png)

---

## 📥 Instalación rápida (Solo jugar — sin instalar nada)

Si solo quieres usar la aplicación con tus amigos **sin instalar Visual Studio ni .NET**:

1. Ve a la sección [**Releases**](../../releases) de este repositorio (a la derecha de la página en GitHub).
2. Descarga el archivo **`VoiceToHotkey-v1.0.0-win-x64.zip`**.
3. Descomprímelo en cualquier carpeta (por ejemplo `Documentos\VoiceToHotkey`) y abre **`VoiceToHotkey.exe`**.

> **Primer inicio automático:** La primera vez que la abras, descargará automáticamente los modelos de voz offline (`sherpa-onnx-moonshine-base-es` + `vosk-model-small-en-us-0.15`, ~180 MB en total) dentro de `data\models\`. Después funciona **100% sin internet**.

---

## ✨ Características Principales

- **Selector de Idioma Activo sin Interferencia (`Español` / `Inglés`):**
  - Mantén aliases en **`Casilla ES`** y **`Casilla EN`** dentro del mismo comando, pero elige con un clic en la barra superior (o bandeja del sistema) qué motor usar en cada partida:
    - **Español (ES):** Motor **`Moonshine v2 Base ES`** con control automático de ganancia (AGC) y comparación fonética latinoamericana.
    - **Inglés (EN):** Motor **`Vosk EN`** con gramática cerrada ultrarrápida y disparo parcial instantáneo (`<60 ms`).
- **Inyección real por Hardware Scan Codes (`Win32 SendInput`):**
  - Compatible con videojuegos en ventana o pantalla completa sin bordes (`KEYEVENTF_SCANCODE` + `KEYEVENTF_EXTENDEDKEY`), modificadores (`Ctrl`, `Shift`, `Alt`, `Win`), botones del mouse (`Click Izquierdo`, `Click Derecho`, `Mouse Central`, `Mouse4`, `Mouse5`) y modos *Tap* o *Toggle (Mantener)*.
  - Botón rápido **`🛡️ Elevar a Admin`** en caso de que el juego ejecute como Administrador.
- **Mini-Orbe Overlay In-Game (`Always-on-Top`):**
  - Orbe arcano flotante de 52×52 px con indicador de idioma y toast estilo *WeakAuras* al disparar comandos (los toasts y el entorno dejan pasar tus clics al juego).
  - **Haz clic sobre el Mini-Orbe** para activar o pausar la detección de voz sin quitar el foco del juego (**Verde = activo**, **Rojo = muteado**), y usa **`Ctrl + Click Izquierdo`** (o `🔓 Mover`) para arrastrarlo a cualquier posición.
- **Botón `🎙️ Aprender` (Auto-Alias Fonético):**
  - Graba rápidamente cómo pronuncias una palabra junto a **Casilla ES** o **Casilla EN** (en inglés usa vocabulario abierto para descubrir cómo te escucha el motor) y añade el alias automáticamente sin borrar tus keywords previas.
- **Umbral Visual de Ruido (`Noise Gate`):**
  - Aguja dorada interactiva (`0%–60%`) directamente sobre la barra de energía del micrófono (arrastrable o con rueda del mouse) para filtrar teclado mecánico o ventiladores.
- **Feedback de Sonido RPG por Comando:**
  - Selector individual de efectos sintetizados en memoria (`Arcane Chime`, `Fire Pulse`, `Healing Aura`, `Tactical Rune`) con botón de previsualización **`🔊`**.
- **Macros / Secuencias Combo (`+ Paso`) & Perfiles JSON:**
  - Encadena varios pasos con espera configurable en ms y variación aleatoria porcentual (**`±Rand %`** `0%–80%` para evitar cadencias periódicas exactas), exporta/importa perfiles en JSON para compartir atajos con tu equipo y usa **Escucha Continua + Mute (`F9`)** o **Push-to-Talk (`Mouse4`)**.

---

## ⚠️ Nota para juegos online (ej. World of Warcraft)

En juegos con reglas estrictas de **1 acción por entrada** (*One Input = One Action*), configura cada comando de voz con **una sola tecla normal** (evita usar secuencias multipaso `+ Paso` con retardos dentro de MMORPGs competitivos; para combinar CDs en WoW, crea la macro dentro del propio `/macro` del juego asignada a una única tecla). Reserva los combos multipaso para juegos *single-player* o productividad.

---

## 🛠️ Compilar desde código fuente (Desarrolladores)

Requiere **.NET 10 SDK** en Windows x64:

```powershell
# Ejecutar en modo desarrollo
dotnet run --project src/VoiceToHotkey/VoiceToHotkey.csproj

# Ejecutar pruebas automatizadas
dotnet test VoiceToHotkey.slnx

# Generar build autocontenido para distribuir (Windows x64)
dotnet publish src/VoiceToHotkey/VoiceToHotkey.csproj -c Release -r win-x64 --self-contained true -o release\VoiceToHotkey
```

## ☕ Apoyar el proyecto

Si **VoiceToHotkey** te resulta útil en tus partidas o streams y quieres invitarme un café, puedes hacerlo de forma totalmente opcional en Ko-fi:

[![Apoyar en Ko-fi](https://ko-fi.com/img/githubbutton_sm.svg)](https://ko-fi.com/sebzduran) — [ko-fi.com/sebzduran](https://ko-fi.com/sebzduran)

---

## 📄 Licencia

Distribuido bajo la licencia [MIT](LICENSE).
