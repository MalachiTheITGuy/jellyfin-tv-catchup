# Plan i zadania

## Jellyfin 12.4

- Parser M3U obsługuje m.in. `tvg-id`, lecz nie zachowuje metadanych `catchup`, `catchup-days` i `catchup-source`. Dane dostawcy archiwum trzeba odczytać osobno lub dodać ich obsługę w kodzie serwera. [M3uParser](https://github.com/jellyfin/jellyfin/blob/v12.4/src/Jellyfin.LiveTv/TunerHosts/M3uParser.cs)
- `GuideManager` przy odświeżaniu prosi o dane od godziny wstecz i wyznacza początek przewodnika na teraz. Wydłużenie zakresu XMLTV u dostawcy samo nie udostępni całej historii w EPG. [GuideManager](https://github.com/jellyfin/jellyfin/blob/v12.4/src/Jellyfin.LiveTv/Guide/GuideManager.cs)
- Jellyfin Web ogranicza selektor przewodnika do dziś i późniejszych dni. W trybie TV kliknięcie trwającego programu odtwarza identyfikator kanału. Ścieżka otwarcia strumienia Live TV także operuje na kanale. Odtwarzanie archiwum wymaga wyboru konkretnej emisji z jej czasem rozpoczęcia i zakończenia. [guide.js](https://github.com/jellyfin/jellyfin-web/blob/v12.4/src/components/guide/guide.js) · [LiveTvMediaSourceProvider](https://github.com/jellyfin/jellyfin/blob/v12.4/src/Jellyfin.LiveTv/LiveTvMediaSourceProvider.cs)
- Serwer ładuje kontrolery z assembly pluginów jako części aplikacji ASP.NET Core. MVP może więc użyć endpointów pluginu oraz małej zmiany w Jellyfin Web i zachować standardową instalację serwera 12.4. [ApiServiceCollectionExtensions](https://github.com/jellyfin/jellyfin/blob/v12.4/Jellyfin.Server/Extensions/ApiServiceCollectionExtensions.cs)

## Kolejność wdrożenia

1. [x] Utworzyć szkielet pluginu z rejestracją usług i resolverem pełnego adresu `catchup="default"`, `{utc}` i `{duration}`.
2. [x] Dostarczyć lokalną playlistę M3U, przewodnik XMLTV, przesuwany feed HLS i archiwum odpowiadające temu samemu feedowi.
3. [ ] Dodać konfigurację źródeł M3U i XMLTV. Parsować metadane catch-up, ograniczyć typy szablonów do obsługiwanych i powiązać XMLTV `channel` z M3U `tvg-id` oraz ID kanału Jellyfin. Rozróżniać dostawców z tym samym `tvg-id`.
4. [ ] Buforować historyczne wpisy XMLTV w granicach retencji kanału. Zachowywać start i koniec w UTC oraz stabilny identyfikator emisji. Usuwać wygasłe wpisy przy aktualizacji i zachowywać ostatnie poprawne dane przy błędzie dostawcy.
5. [ ] Udostępnić autoryzowane endpointy historii i odtwarzania po ID emisji. Stosować uprawnienia Live TV i sprawdzać retencję przy każdym żądaniu. Pobierać media wyłącznie ze skonfigurowanych źródeł, nie ujawniać poświadczeń IPTV i ustalić obsługę przekierowań.
6. [ ] Sprawdzić ścieżkę odtwarzania w Web 12.4 z autoryzowanym adresem mediów pluginu. Zweryfikować MPEG-TS/HLS, przewijanie i odtwarzanie w przeglądarce. Jeśli klient wymaga `PlaybackInfo`, sprawdzić model odtwarzalnej pozycji i `IMediaSourceProvider`, aby korzystać z transkodowania Jellyfin.
7. [ ] W Jellyfin Web dodać daty historyczne, pobieranie emisji z pluginu i akcję **Odtwórz z archiwum** przy dostępnych programach. Zidentyfikować emisję w obu źródłach po kanale i czasie UTC. Zachować obsługę transmisji na żywo i nagrywania. Dla pozostałych klientów osobno zweryfikować obsługę akcji.
8. [ ] Przeprowadzić próbę na serwerze 12.4 z mikroserwerem. W EPG wybrać dwie wcześniejsze emisje i porównać kolor i ton z odpowiednimi segmentami feedu, również po przejściu przez północ UTC. Sprawdzić brak akcji dla nieobsługiwanych kanałów, programów przyszłych i wygasłych oraz odmowę dla kont bez dostępu do Live TV.
9. [ ] Dopiero po zweryfikowaniu MVP dodać warianty `append`, `shift` i szablony konkretnych dostawców według zebranych przykładów.

MVP jest gotowe, gdy z siatki EPG Jellyfin Web użytkownik może odtworzyć zakończoną audycję od początku i otrzymać strumień dla tej właśnie emisji.
