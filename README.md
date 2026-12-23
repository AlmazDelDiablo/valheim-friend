# Valheim Friend

Autonomous Valheim companion.

2 layers of actions:
1. Fast: a local BepInEx plugin does character control, fighting, gathering and building.
2. Slow: Claude Code decides what to do and why.

This is an experimental project, nothing really interesting here (yet).

## Как запустить

Нужны Linux, Steam-версия Valheim, podman, Python 3 и Claude Code.

1. Сделай копию своих миров и персонажей.
2. Распакуй [BepInExPack Valheim](https://thunderstore.io/c/valheim/p/denikson/BepInExPack_Valheim/) в папку игры. Если игра не в `~/.local/share/Steam/steamapps/common/Valheim`, задай `VALHEIM_DIR`.
3. `./build.sh` — собрать и установить плагин.
4. `./play.sh` — открыть игру в отдельном тестовом мире `ClaudePoC` персонажем `Claude`. Steam должен быть запущен. Обычный запуск из Steam остаётся без модов.
5. В другом терминале: `claude "Играй: построй дом"`. При первом запуске подтверди доверие к папке.

**Чат.** Запусти `claude "Слушай чат и делай, что просят"`. То, что набрано в чате на этом же компьютере, бот считает командой сразу. Чтобы он слушался игрока с другого клиента, пусть тот напишет что-нибудь рядом с ботом: `./bot chat` покажет его `id`. Добавь этот `id` отдельной строкой в `players.txt` (файл не попадает в репозиторий). Издалека пиши через `/s`: обычная речь слышна только на 15 м.

**Второй аккаунт на том же компьютере.** Нужны второй аккаунт Steam с купленной Valheim и отдельный Steam: `flatpak install --user flathub com.valvesoftware.Steam`. Установи в нём игру, запусти `./second.sh` и впиши в параметры запуска Valheim `./start_game_bepinex.sh %command% -console`. Эта копия всегда идёт с плагином, а основную запускай из обычного Steam без мода: два плагина сразу займут один порт.

**F8** в игре забирает управление у бота и возвращает его. Журнал решений и скриншоты — в `logs/`.

Плагин слушает только `127.0.0.1:28770`. Любая программа на этом компьютере может управлять ботом, пока игра запущена через `play.sh`.

Приёмы управления персонажем подсмотрены в [valheim-cli](https://github.com/swear01/valheim-cli) (MIT).
