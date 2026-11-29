# Jellyfin IPTV Catch-up

Szkielet pluginu dla Jellyfin 12.4 i lokalny mikroserwer IPTV. Docelowo użytkownik otwiera zakończony program w EPG i wybiera **Odtwórz z archiwum**.

Plugin rejestruje resolver adresów dla `catchup="default"`. Resolver podstawia czas startu Unix UTC i długość programu w sekundach oraz sprawdza okno retencji. Integracja z Jellyfin EPG i odtwarzaczem jest opisana w [planie](PLAN.md).

## Budowanie pluginu

```bash
dotnet build -c Release
```

Wymagany jest .NET SDK 10. Plugin kompiluje się z pakietem `Jellyfin.Controller` 12.4.0, odpowiadającym wydaniu serwera pod tagiem `v12.4`. Do próby załadowania na serwerze skopiuj `Jellyfin.Plugin.TvCatchup.dll` z `src/Jellyfin.Plugin.TvCatchup/bin/Release/net10.0/` do podkatalogu w katalogu pluginów Jellyfin i zrestartuj serwer.

## Mikroserwer testowy

Wymagane są Python 3.10+ i FFmpeg z `libx264`.

```bash
python3 tools/catchup-lab/server.py
```

- M3U dla tunera IPTV: `http://127.0.0.1:8097/playlist.m3u`
- XMLTV dla dostawcy przewodnika: `http://127.0.0.1:8097/guide.xml`
- Przesuwany stream HLS: `http://127.0.0.1:8097/live.m3u8`

Jeśli Jellyfin działa poza środowiskiem mikroserwera, uruchom skrypt z `--bind 0.0.0.0 --base-url http://ADRES_OSIĄGALNY_Z_JELLYFIN:8097` i udostępnij port między środowiskami. Dla serwera w tym samym środowisku wystarcza konfiguracja domyślna.

Programy trwają po minucie. Każdej minucie przypisany jest jeden z trzech klipów, różniących się kolorem i tonem. HLS przesuwa się wraz z zegarem i obejmuje trzy ostatnie zakończone minuty. Archiwum udostępnia ten sam materiał dla wybranej minuty z ostatnich 24 godzin. Klipy powstają przy starcie w katalogu tymczasowym, usuwanym po zamknięciu skryptu.

Poniższa komenda odtwarza za pomocą FFplay ostatni zakończony program. Czas startu odpowiada wpisowi w XMLTV i podstawieniu `{utc}` z M3U.

```bash
start=$(python3 -c 'import time; print(int(time.time()) // 60 * 60 - 60)')
ffplay "http://127.0.0.1:8097/archive.ts?utc=${start}&duration=60"
```
