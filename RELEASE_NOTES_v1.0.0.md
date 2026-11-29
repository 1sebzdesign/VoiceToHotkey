# 🔮 VoiceToHotkey v1.0.0 — Santuario Gótico Edition

¡Primera versión pública lista para usar en Windows 64 bits (**100% offline**, sin instalación previa de .NET)!

---

## 📥 Cómo instalar en 3 pasos (para jugar ya)

1. Descarga **`VoiceToHotkey-v1.0.0-win-x64.zip`** desde la sección **Assets** al final de esta publicación.
2. Haz clic derecho sobre el `.zip` ➔ **Extraer todo...** en la carpeta que prefieras (por ejemplo `Documentos\VoiceToHotkey`).
3. Abre **`VoiceToHotkey.exe`**.
   > En el primer arranque descargará automáticamente los modelos locales de voz (~180 MB en `data\models\`). A partir de ahí funciona **sin conexión a internet**.

---

## ✨ Qué incluye esta versión

- **Doble motor sin interferencia (`ES` / `EN`):** Alterna con un clic entre **Moonshine v2 Base Español** (alta precisión en español latino + AGC) y **Vosk EN** (disparo ultrarrápido `<60 ms` en inglés).
- **Mini-Orbe Overlay In-Game (`🔮 Overlay`):** Orbe flotante *Always-on-Top* con toast estilo *WeakAuras*. Haz **clic en el Mini-Orbe** para activar/pausar la detección de voz sin quitar el foco del juego (**Verde = escuchando**, **Rojo = desactivado**) y usa **`Ctrl + Click Izquierdo`** (o `🔓 Mover`) para moverlo libremente.
- **Botón `🎙️ Aprender` (Auto-Alias Fonético):** Graba una palabra frente al micrófono y agrega automáticamente cómo la interpreta el motor de voz.
- **Umbral Visual de Ruido (`Noise Gate`):** Arrastra (o usa la rueda del mouse sobre) la aguja dorada en la barra de energía del micrófono (`0%–60%`) para bloquear ruidos de fondo.
- **Feedback de Sonido RPG por Comando:** Efectos sintetizados integrados (`Arcane Chime`, `Fire Pulse`, `Healing Aura`, `Tactical Rune`) con prueba inmediata `🔊`.
- **Hardware ScanCodes + Macros Combo (`+ Paso`):** Envío real vía `Win32 SendInput`, soporte para `Click Izquierdo`, `Click Derecho`, `Mouse Central`, `Mouse4/5`, modo *Tap* / *Toggle (Mantener)*, secuencias multipaso con espera y **aleatorización porcentual (`±Rand %` `0%–80%`)** para evitar disparos periódicos idénticos, además de perfiles exportables en `.json`.

---

## 🎮 Controles rápidos por defecto

| Acción | Atajo predeterminado |
| :--- | :--- |
| **Mutear / Desmutear micrófono** | `F9` o clic directo en el Mini-Orbe / Orbe principal (**Verde** ⇄ **Rojo**) |
| **Push-to-Talk (PTT)** | `Mouse4` (botón lateral) |
| **Mover el Mini-Orbe en modo `🔒 Fijo`** | Mantener **`Ctrl + Click Izquierdo`** sobre el Mini-Orbe |
| **Ajustar Noise Gate** | Arrastrar la línea dorada sobre la barra de audio |

> 💡 **Tip para juegos elevados / MMORPGs:** Si un juego corre como Administrador y no recibe las teclas, pulsa **`🛡️ Elevar a Admin`** en la barra superior. En juegos online como *World of Warcraft*, utiliza **1 comando de voz = 1 tecla** (sin secuencias multipaso `+ Paso`) para respetar las políticas del juego.

---

## ☕ Apoyar el proyecto

Si la herramienta te sirve en tus partidas y quieres apoyar su desarrollo de forma opcional:

[![Apoyar en Ko-fi](https://ko-fi.com/img/githubbutton_sm.svg)](https://ko-fi.com/sebzduran) — [https://ko-fi.com/sebzduran](https://ko-fi.com/sebzduran)
