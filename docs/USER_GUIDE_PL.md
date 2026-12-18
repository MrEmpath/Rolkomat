# Instrukcja Użytkowania — Rollkomat

**Rollkomat** to lokalna, w pełni przenośna (**standalone / portable**) aplikacja desktopowa dla systemu Windows (działająca **100% offline**), zoptymalizowana pod **tryb pełnoekranowy 16:9 (1920×1080)** i stworzona do szybkiego montażu krótkich form wideo („rolek” / reelsów) z surowych nagrań HD i 4K — z wbudowanym wielościeżkowym edytorem wideo oraz opcjonalnym jednokierunkowym eksportem do **VEGAS Pro 19**.

> **Nienaruszalna zasada bezpieczeństwa (Non-Destructive):** Rollkomat **nigdy** nie modyfikuje, nie nadpisuje, nie przycina, nie zmienia nazw ani nie usuwa Twoich oryginalnych plików wideo, zdjęć ani muzyki `.mp3`/`.wav`. Wszystkie oryginalne media są otwierane wyłącznie w trybie **tylko do odczytu (read-only)**.

---

## 1. Jak działa Rollkomat? (Ogólny przepływ pracy)

Zamiast ręcznie oglądać dziesiątki lub setki surowych ujęć, zapisywać dobre momenty i ręcznie docinać je do rytmu muzyki, Rollkomat dzieli pracę na **pięć przejrzystych zakładek**:

1. **`AI & Model Settings`** — wybór jednego z 5 ciemnych motywów, połączenie z lokalnym serwerem AI (**LM Studio**) lub opcjonalnymi modelami `[Online]` oraz wybór modeli **Vision** (Moduł 1) i **Text LLM** (Moduł 2).
2. **`Module 1: Video Scanner`** — wskazujesz folder z nagraniami. Program wyciąga kilka tymczasowych, pomniejszonych klatek z każdego klipu, wysyła je do modelu Vision i zapisuje lekki plik opisu (`<nazwa_klipu>.rollkomat.json`) obok filmu.
3. **`Module 2: Reel Builder`** — wrzucasz przeskanowane klipy (oraz opcjonalnie zdjęcia `.jpg`/`.png`/`.bmp` i muzykę `.mp3`). Program rysuje falę dźwiękową, wykrywa **BPM**, układa montaż do rytmu, pozwala blokować ujęcia (**Lock**) i regenerować resztę (**Regenerate Unlocked**), a następnie przekazać oś czasu do Modułu 3 (**`Send to Video Editor →`**) lub wyeksportować ją do **VEGAS Pro 19**.
4. **`Module 3: Video Editor`** — wbudowany, wielościeżkowy edytor wideo (`T1..Tn` Tekst, `V1..Vn` Wideo/Zdjęcia, `A1..An` Audio) z koszykiem mediów (Drag & Drop), podglądem klatki i napisów pod głowicą (playhead), Inspektorem klipu, przycinaniem krawędzi, cięciem `Split (S)`, przyciąganiem do beatów (`Snap to Beats`), `Ripple Edit` i historią `Undo/Redo`.
5. **`Video Editor Settings`** — dedykowana zakładka ustawień przenośności i sprzętu (jednym kliknięciem przełączysz profil **NVIDIA RTX 3060** lub **Legacy / Low-End GPU Safe Mode**, np. GeForce GT 540M; skonfigurujesz jakość/FPS podglądu, bufor audio, przenośne ścieżki `<AppDir>\ffmpeg\` oraz uruchomisz diagnostykę sprzętu).

> **Tryb pełnoekranowy 16:9 (1920×1080):** W dowolnym momencie naciśnij **`F11`** (lub kliknij **`⛶ Fullscreen (F11)`** w górnym pasku; **`Esc`** lub **`F11`** przywraca okno), aby pracować na pełnym ekranie panoramicznym. Automatyczny start zmaksymalizowany możesz zmienić w **Video Editor Settings**.

---

## 2. Wymagania wstępne i pierwsza konfiguracja

Przed pierwszym uruchomieniem upewnij się, że na komputerze z systemem Windows 10/11 masz zainstalowane trzy lokalne narzędzia towarzyszące:

| Narzędzie | Do czego służy w Rollkomat? | Wymagane? |
|---|---|---|
| **LM Studio** (lub inny serwer zgodny z API OpenAI) | Uruchamia lokalne modele AI (Vision i Text) na Twojej karcie graficznej (GPU) bez wysyłania czegokolwiek do chmury. | **Tak** (dla Modułu 1 i 2) |
| **FFmpeg & FFprobe** | Odczytuje dane techniczne filmów (rozdzielczość, FPS, czas trwania, ścieżki audio), wyciąga tymczasowe klatki do analizy, dekoduje `.mp3` do wykrywania BPM i składa szybki podgląd 540p. | **Tak** |
| **Python 3.10+ z biblioteką `pyaaf2`** (w lokalnym `.venv`) | Generuje binarne pliki osi czasu **AAF** dla VEGAS Pro 19. | Tylko jeśli chcesz eksportować do **AAF** |

### Automatyczna instalacja FFmpeg i `pyaaf2`

W katalogu głównym projektu uruchom w PowerShell gotowy skrypt instalacyjny:

```powershell
powershell -ExecutionPolicy Bypass -File .\scripts\setup-tools.ps1
```

Skrypt sprawdzi (lub zainstaluje przez `winget`) pakiet **FFmpeg/FFprobe** oraz utworzy lokalne środowisko Python `.venv` z zainstalowaną biblioteką `pyaaf2`. Stan `pyaaf2` możesz później w dowolnej chwili sprawdzić przyciskiem **Check Python / pyaaf2** w zakładce **LM Studio Settings**.

### Przygotowanie LM Studio

1. Zainstaluj i uruchom **LM Studio**.
2. Pobierz dwa lokalne modele dopasowane do pamięci VRAM Twojej karty graficznej (np. dla karty z 12 GB VRAM, takiej jak RTX 3060):
   - **Model Vision (dla Modułu 1)** — model multimodalny potrafiący analizować obrazy (np. z rodziny *Qwen-VL*, *LLaVA*, *Gemma Vision* itp.).
   - **Model Tekstowy (dla Modułu 2)** — szybki model dobrze generujący czysty JSON (może to być również ten sam model co w Module 1, jeśli pozostawisz pole Modułu 2 puste).
3. W LM Studio przejdź do zakładki **Developer / Local Server** i uruchom lokalny serwer (domyślny adres: `http://localhost:1234/v1`).

---

## 3. Zakładka `AI & Model Settings` — LM Studio, modele sieciowe i ochrona VRAM

W zakładce **AI & Model Settings** konfigurujesz motyw wizualny aplikacji, połączenie z lokalnym serwerem LM Studio oraz opcjonalne zdalne modele sieciowe kompatybilne z OpenAI (np. **OpenRouter**):

- **Appearance — Dark Visual Theme (5 ciemnych motywów):** Na górze zakładki możesz w dowolnym momencie przełączyć się między 5 nowoczesnymi, niemęczącymi wzroku paletami ciemnymi: **1. Studio Slate** *(domyślny neutralny grafit NLE)*, **2. Midnight Amber** *(ciepły antracyt ze złotym bursztynem — minimum niebieskiego światła)*, **3. Nordic Dusk** *(matowy granatowo-szary o łagodnym kontraście)*, **4. Fluent Obsidian** *(warstwowy ciemny styl Windows 11)* oraz **5. Forest Moss** *(organiczny grafit z szałwiową zielenią)*. Zmiana działa **natychmiast bez restartu** we wszystkich oknach (łącznie z paskiem tytułu Windows, falą audio i otwartą instrukcją `? User Guide`) i jest automatycznie zapisywana w `%LocalAppData%\Rollkomat\local-settings.json`.
- **Base URL (LM Studio):** Adres lokalnego serwera, domyślnie `http://localhost:1234/v1` (możesz też podać `http://127.0.0.1:1234`).
- **LM Studio API Bearer Token (opcjonalny):** Jeśli włączyłeś autoryzację tokenem w LM Studio, wklej go tutaj. Token jest zapisywany **poza repozytorium Git** w pliku `%LocalAppData%\Rollkomat\local-settings.json` i szyfrowany systemowym mechanizmem **Windows DPAPI** (tylko dla Twojego konta Windows). Jeśli LM Studio nie wymaga tokena, zostaw pole puste.
- **Automatyczne odświeżanie przy starcie i przycisk `↻ Refresh Models`:** Po uruchomieniu Rollkomat cicho pobiera w tle pełną listę lokalnych modeli z LM Studio (`GET /api/v1/models` z zapasowym `GET /v1/models`) oraz weryfikuje skonfigurowane modele sieciowe — bez blokowania okna i bez nadpisywania zapisanych domyślnych modeli. Jeśli LM Studio było wyłączone podczas startu, kliknij **`↻ Refresh Models (LM Studio + Network)`** po jego uruchomieniu.
- **Preferred Model — Module 1 (Vision) & Module 2 (Text):** Obie listy rozwijane wyświetlają wszystkie lokalne modele `[LM Studio]` oraz wyłącznie ręcznie dodane przez Ciebie modele sieciowe `[Online]`. Jeśli dla Modułu 2 wybrano **(Use Module 1 model as fallback)**, dziedziczy on model, adres i token Modułu 1.
- **Network Models (`+ Add Network Model`):** Pozwala dodawać niezależne profile modeli sieciowych (np. OpenRouter `https://openrouter.ai/api/v1`, Google Gemini `https://generativelanguage.googleapis.com/v1beta/openai/` lub dowolne API OpenAI-compatible). Każdy wiersz ma własną opcjonalną **Nazwę (Label)**, **Base URL**, osobno szyfrowany przez DPAPI **API Token** oraz **Model ID**. Kliknij **`Fetch`** przy wierszu (lub globalne **`↻ Refresh Models`**), aby pobrać katalog `/models` z tego adresu, wpisz fragment nazwy w **Filter catalog** (np. `gemini`, `claude`, `vision`), aby szybko zawęzić listę OpenRoutera (`[Vision]` oznacza modele obsługujące obrazy), i wybierz model z listy albo wpisz `Model ID` ręcznie. Dla restrykcyjnych dostawców, którzy nie obsługują opcjonalnego parametru `seed` z OpenAI (takich jak Google Gemini), Rollkomat automatycznie pomija pole `seed` (lub jednorazowo ponawia żądanie bez niego i zapamiętuje ten endpoint na czas sesji), nadal zachowując parametr `temperature` i zasady z promptu.
- **Check Python / pyaaf2:** Weryfikuje, czy lokalny mostek `tools/aaf_bridge.py` może generować pliki AAF.
- **Master Skill Prompts:** Trzy edytowalne pola z instrukcjami systemowymi AI (szczegółowo opisane w Rozdziale 7) oraz przyciski **Reset to Default**.
- **Save Settings & Master Prompts:** Zapisuje konfigurację lokalną i sieciową w `%LocalAppData%\Rollkomat\local-settings.json`.

### Jak działa Model Guard i ochrona przy modelach sieciowych?

- **Lokalne modele `[LM Studio]` (ochrona VRAM):** Przed każdym uruchomieniem Modułu 1 lub Modułu 2 Rollkomat uruchamia automatyczny mechanizm **Model Guard**:
  1. Pyta LM Studio (`/api/v1/models`), jakie modele są aktualnie załadowane w pamięci GPU (VRAM).
  2. Jeśli załadowany jest inny model niż ten wybrany dla bieżącego modułu, Rollkomat **automatycznie go wyładowuje** (`/api/v1/models/unload`), zwalniając pamięć VRAM.
  3. Następnie **automatycznie ładuje** właściwy model (`/api/v1/models/load`).
  Dzięki temu nawet na kartach z 12 GB VRAM możesz bezpiecznie używać dużego modelu Vision w Module 1 oraz innego dużego modelu tekstowego w Module 2 bez ręcznego przełączania ich w LM Studio.
- **Modele sieciowe `[Online]`:** Mechanizm Model Guard jest **automatycznie pomijany**. Przed uruchomieniem skanowania w Module 1, analizy brakujących klipów na żądanie lub generowania/regeneracji rolki w Module 2 na modelu `[Online]`, Rollkomat wyświetla **okno potwierdzenia z możliwością przerwania**, informujące o docelowym modelu, adresie i zakresie wysyłanych danych (pomniejszone klatki JPEG w Module 1; tekstowe metadane `.rollkomat.json` w Module 2 — oryginalne pliki wideo/audio nigdy nie są wysyłane ani modyfikowane).

---

## 4. Moduł 1: Skaner Wideo (`Module 1: Video Scanner`)

Zadaniem Modułu 1 jest obejrzenie surowych nagrań i stworzenie dla każdego z nich pliku „notatki montażowej” (**sidecar JSON**).

### Obsługiwane formaty i kodeki
- Rozszerzenia: `.mp4`, `.mov`, `.mkv`, `.avi`, `.mts`, `.m2ts`, `.mxf`, `.wmv`.
- Kodeki: m.in. **H.264 (AVC)** oraz **H.265 (HEVC)** w rozdzielczościach HD (1080p) i 4K (2160p).

### Praca krok po kroku
1. **Source Video Clips Folder:** Wskaż folder z nagraniami (przycisk `Browse...`). Opcja **Include subfolders when scanning** jest domyślnie włączona, więc program przeszuka również podfoldery.
2. **Scanning Prompt:** Opisz krótko, na co AI ma zwrócić szczególną uwagę podczas oglądania ujęć (możesz pisać po polsku lub po angielsku, np. *„Szukaj dynamicznych ujęć z koncertu, uśmiechniętych ludzi, dobrego światła scenicznego i wyraźnych zbliżeń”*).
3. **Sampling Preset (częstotliwość pobierania klatek):** Ponieważ filmy mogą trwać od 2 sekund do kilku minut w 4K, program nie wysyła całego filmu do AI, lecz wybiera reprezentatywne klatki:

| Preset | Odstęp czasowy | Maks. klatek na klip | Kiedy używać? |
|---|---|---|---|
| **Fast** | co 5 s | maks. 12 | Bardzo długie nagrania lub szybki wstępny przegląd dużej liczby plików. |
| **Balanced** *(domyślny)* | co 2 s | maks. 20 | Najlepszy kompromis między szybkością a dokładnością dla większości materiałów. |
| **Detailed** | co 1 s | maks. 40 | Dynamiczne ujęcia, gdzie w każdej sekundzie zmienia się akcja lub ostrość. |
| **Custom** | własny | własny | Gdy chcesz ręcznie ustawić odstęp i limit klatek. |

> Dla bardzo krótkich klipów (np. 1–2 sekundy) Rollkomat zawsze pobierze co najmniej 1–2 reprezentatywne klatki, żeby żaden plik nie został pominięty.

4. **Kliknij `Start Scan`:**
   - Jeśli w folderze istnieją już pliki `.rollkomat.json`, program zatrzyma się i zapyta, co zrobić: **Skip Existing** (pomiń już przeskanowane), **Overwrite All** (przeskanuj i nadpisz wszystko) lub **Cancel**.
   - Dla każdego klipu `ffprobe` odczytuje metadane, a `ffmpeg` wypakowuje tymczasowe, pomniejszone klatki JPEG (maks. szerokość **1024 px**) do folderu tymczasowego `%TEMP%\Rollkomat\scan-<guid>`. Po zakończeniu klipu pliki tymczasowe są automatycznie usuwane.
   - Każdą klatkę ogląda model Vision, a na końcu generowane jest podsumowanie całego klipu.
   - Bezpośrednio pod paskiem postępu (zarówno w Module 1, jak i w Module 2) widoczny jest pasek **AI Metrics** aktualizowany na żywo po każdym zapytaniu — pokazuje średnią prędkość generacji (`Avg tok/s`), prędkość ostatniego zapytania oraz zużycie tokenów (`In` / `Out` / `Total` i `Thinking`, gdy model zwraca tokeny rozumowania), a na koniec operacji zapisuje podsumowanie `[METRICS]` w logu aktywności.
   - Możesz w dowolnym momencie bezpiecznie przerwać proces przyciskiem **`Cancel Scan`**.

### Co powstaje po skanowaniu? (Plik sidecar `<klip>.rollkomat.json`)

Obok każdego filmu (np. `wakacje_01.mp4`) pojawia się lekki plik `wakacje_01.mp4.rollkomat.json`. Zawiera on:
- metadane techniczne (`duration_seconds`, `fps`, `width`, `height`, `total_frames`, `codec`),
- ogólne podsumowanie klipu (`clip_summary`), wskazówki dla montażysty (`overall_editor_notes`) i tagi (`tags`),
- listę ocenionych klatek (`frames[]`) z numerem klatki, znacznikiem czasu (`timecode`), opisem wizualnym, oceną ostrości (`1–5`) i poziomem ruchu (`static` / `slow` / `medium` / `dynamic`).

Dzięki temu plikowi Moduł 2 może błyskawicznie planować montaż bez ponownego oglądania ciężkich plików 4K!

---

## 5. Moduł 2: Kreator Rolki (`Module 2: Reel Builder`)

W Module 2 łączysz opisane klipy wideo, opcjonalne zdjęcia statyczne i podkład muzyczny w kompletną oś czasu rolki.

### Krok 1: Parametry projektu (lewa/górna sekcja)

| Parametr | Znaczenie dla początkującego montażysty |
|---|---|
| **Project Name** | Nazwa projektu (używana również jako domyślna nazwa pliku eksportu). |
| **Resolution** | Docelowa rozdzielczość: **HD (1080p)** lub **4K (2160p)**. |
| **Orientation** | **Portrait 9:16** (pionowe rolki: TikTok, Instagram Reels, YouTube Shorts — domyślne) lub **Landscape 16:9** (poziomy format YouTube / TV). |
| **FPS** | Klatkaż projektu zgodny z VEGAS Pro 19: `23.976`, `24`, `25`, `29.97`, `30` *(domyślny)*, `50`, `59.94`, `60`. Najlepiej wybrać wartość odpowiadającą większości Twoich nagrań. |
| **Frame Scaling** | Sposób dopasowania klipu o innych proporcjach (np. poziomego wideo w pionowej rolce 9:16): **Fill / Center Crop** (wypełnia cały ekran, przycinając boki — domyślne) lub **Fit / Letterbox** (mieści cały obraz w kadrze, dodając czarne pasy). |
| **Target Duration (s)** | Docelowa długość rolki w sekundach (typowo 30–45 s). |
| **Min Repeat Gap (s)** | Minimalny odstęp w sekundach, zanim ten sam klip wideo będzie mógł pojawić się ponownie na osi czasu (domyślnie **8 s**). Wartość `> 0` zapobiega pojawianiu się tego samego klipu dwa razy z rzędu. |
| **Mute original clip audio (keep tracks)** | Wycisza oryginalny dźwięk z nagrań na podglądzie oraz ustawia ścieżkę audio klipów jako wyciszoną w eksporcie do VEGAS Pro 19 — **bez jej usuwania**. W VEGAS możesz ją jednym kliknięciem odciszyć, jeśli będziesz chciał usłyszeć np. okrzyk lub dźwięk silnika. |
| **Export Format** | Format eksportu do VEGAS Pro 19: `XML`, `VEGAS Text EDL`, `CMX 3600 EDL` lub `AAF` (szczegóły w Rozdziale 6). |

### Krok 2: Workspace (Media Bin) — dodawanie materiałów

Możesz dodawać pliki przyciskami lub **przeciągając je bezpośrednio z Eksploratora Windows (Drag & Drop)** (duplikaty ścieżek są automatycznie ignorowane):
- **Przeskanowane klipy wideo** (posiadające `.rollkomat.json`) — od razu gotowe do montażu.
- **Nieprzeskanowane klipy wideo** (bez `.rollkomat.json`) — pojawią się na liście jako **wyszarzone (`Not analyzed`)**. Program natychmiast zaproponuje ich przeskanowanie w Module 1 (możesz to też wywołać później przyciskiem **`Analyze Missing Clips`**). Po zakończeniu analizy wiersze automatycznie staną się aktywne.
- **Zdjęcia statyczne (`.jpg`, `.jpeg`, `.png`, `.bmp`)** — idealne na planszę tytułową, logo lub planszę końcową. Dla każdego zdjęcia możesz ustawić domyślny czas wyświetlania oraz pozycję: `Auto`, `Start` (początek rolki) lub `End` (koniec rolki).
- **Checkbox `Required` (`Must-include`):** Zaznacz przy klipach lub zdjęciach, które **muszą** znaleźć się w wygenerowanej rolce.
- **Wizualne miniatury 25% / 50% / 75% i opis w dymku (ToolTip):** Zamiast kolumny tekstowej Workspace wyświetla **3 duże miniatury (z 25%, 50% i 75% czasu trwania)** dla każdego klipu wideo (zarówno przeanalizowanego, jak i nieprzeskanowanego) oraz jedną miniaturę dla zdjęć statycznych. Miniatury są generowane w tle przez FFmpeg (read-only) i zapisywane w lekkim pliku cache `<klip>.rollkomat.thumbs` obok pliku wideo (z automatycznym fallbackiem do `%LocalAppData%\Rollkomat\ThumbCache\` dla folderów tylko do odczytu), dzięki czemu przy kolejnym otwarciu ładują się błyskawicznie. Po najechaniu myszką na wiersz lub miniatury opis z sidecara / status wyświetla się w **dymku (`ToolTip`)**.
- **Okno podglądu klipu (`Preview Clip` lub dwuklik):** Zaznacz dowolny klip lub zdjęcie i kliknij **`Preview Clip`** (albo kliknij wiersz **dwukrotnie**), aby otworzyć osobne okno podglądu z przyciskami `Play / Pause`, `Stop`, suwakiem przewijania, licznikiem czasu oraz regulacją głośności i wyciszeniem (`Spacja` przełącza odtwarzanie, `Esc` zamyka okno). Gdy okno jest otwarte, kliknięcie innego wiersza w Workspace automatycznie przełącza podgląd na nowy plik. Jeśli kodek lub kontener (np. 10-bit H.265/HEVC, `.mkv`, `.mxf`, `.mts`) nie jest obsługiwany natywnie przez systemowy odtwarzacz Windows, Rollkomat automatycznie przygotuje tymczasowy podgląd przez FFmpeg (read-only) i usunie plik tymczasowy po zmianie klipu lub zamknięciu okna. Odtwarzanie automatycznie pauzuje odtwarzacz muzyki i podgląd rolki (i odwrotnie).
- **Usuwanie wielu plików naraz (`Remove Selected` / `Delete`):** Zaznacz wiele wierszy z `Ctrl` lub `Shift` i kliknij **`Remove Selected (N)`** lub naciśnij klawisz **`Delete`**, aby usunąć wszystkie zaznaczone pozycje z Workspace naraz (oryginalne pliki na dysku pozostają nietknięte).

### Krok 3: Muzyka `.mp3`, podgląd amplitudy, odsłuch, BPM i rytm cięć (Cut Cadence)

1. **Automatyczna lokalna analiza (`Browse .mp3...` lub Drag & Drop):** Wczytaj opcjonalny plik muzyczny **`.mp3`** przyciskiem **`Browse .mp3...`** albo metodą **Drag & Drop** bezpośrednio na panel Music Track. Rollkomat automatycznie uruchomi pojedynczy, ściśle read-only przebieg FFmpeg + C#, wyliczając czas trwania, **podgląd amplitudowy (waveform)** całego utworu (słupki peak + RMS) oraz **BPM** i **`Beat Offset (s)`**.
2. **Interaktywny wykres amplitudy i niezależny odtwarzacz:**
   - Wykres pokazuje falę amplitudy całego utworu, dynamiczną **oś czasu (`mm:ss`)** z podglądem czasu pod kursorem, **podświetlone aktywne okno rolki** (`[Audio Start .. Audio Start + Target Duration]` wraz z ostrzeżeniem, jeśli rolka sięga poza koniec utworu), zielony znacznik **`START`** oraz bursztynowy kursor odtwarzania (**playhead**).
   - **Kliknięcie lub przeciągnięcie** na wykresie przewija wyłącznie odsłuch (playhead), nie zmieniając przypadkowo `Audio Start (s)`.
   - Używaj przycisków **`Play / Pause`**, **`Stop`**, **`Jump to Start`** oraz **`Set Start Here`** (zapisuje bieżącą pozycję kursora do `Audio Start (s)`). Start odsłuchu muzyki automatycznie pauzuje dolny podgląd wideo (`PreviewPlayer`) i odwrotnie.
3. **Automatyczne dopasowanie rytmu po zmianie `Audio Start (s)`:** Po ustawieniu nowego `Audio Start (s)` przyciskiem **`Set Start Here`** lub po edycji pola Rollkomat automatycznie przelicza **BPM i `Beat Offset (s)`** dla nowego fragmentu, dzięki czemu cięcia wideo idealnie siadają na beat. Jeśli wpisałeś własne BPM ręcznie (`30–300`), Rollkomat zachowuje Twoje ręczne BPM i przelicza automatycznie wyłącznie **`Beat Offset (s)`**. Przycisk **`Detect BPM`** wymusza pełną ponowną analizę.
4. **Wczytywanie projektu `.rkmproj`:** Po wczytaniu zapisanego projektu z przypisanym plikiem `.mp3` aplikacja automatycznie odbudowuje w tle sam wykres amplitudy bez nadpisywania zapisanych `Audio Start`, `BPM` i `Beat Offset`.
5. **Cut Cadence (gęstość cięć):** Określa, co ile uderzeń muzyki następuje zmiana ujęcia:
   - Wartości stałe: **`1`, `2`, `4`, `8`, `16`, `32`, `64`, `128` beats** (np. przy 120 BPM jedno uderzenie trwa 0,5 s, więc `4 beats` to cięcie co 2 sekundy).
   - **`AI Mode`:** Model AI sam dobiera dynamiczne długości ujęć w oparciu o rytm (np. krótsze ujęcia w dynamicznych momentach, dłuższe w spokojniejszych).

### Krok 4: Wariantywność krok po kroku, generowanie, odporność na błędy, blokowanie ujęć i podgląd

1. **Wybierz tryb losowania klipów, poziom wariantywności i ziarno (`Seed`):**
   - **Clip Selection Mode (Slot-by-Slot):**
     - **Mini-Pool Iterative:** dla każdego slotu losuje małą paczkę sprawnych, przeskanowanych klipów z Workspace i prosi lokalny model LLM o wybór najlepszego ujęcia w krótkiej odpowiedzi JSON (szybkie i odporne na ucinanie dużego JSON-a).
     - **Single-Clip Iterative:** losuje po 1 przeskanowanym klipie na zapytanie, sprawdza czy pasuje do promptu (`match: true/false`), a jeśli nie pasuje — losuje kolejny aż do znalezienia trafienia.
   - **Variety Level:** wybierz jeden z 4 edytowalnych poziomów skonfigurowanych w zakładce **`LM Studio Settings` -> Module 2 Variety Presets** (`Temperature` `0.0–1.5`, rozmiar mini-puli `2–8`, polityka wyboru kadru `source_in` oraz unikanie klipów z poprzedniej generacji). Aktywne parametry wyświetlają się na żywo pod listą.
   - **Seed:** pozostaw puste, aby przy każdym kliknięciu generować nowe losowe ziarno (duża różnorodność na tym samym prompcie), albo wpisz dodatnią liczbę całkowitą, aby odtworzyć dany układ.
2. Wpisz **Editorial / Assembly Prompt** (instrukcję montażową, np. *„Zacznij od planszy tytułowej, potem spokojne krajobrazy, a od połowy przyspiesz z dynamicznymi ujęciami akcji”*) i kliknij **`Generate Reel`**.
3. **Obsługa wadliwych plików i sprawdzanie statusu LM Studio:**
   - Jeśli **zwykły (odblokowany, opcjonalny)** plik zniknął z dysku, ma 0 bajtów, uszkodzony sidecar lub wywoła błąd FFmpeg podczas podglądu, Rollkomat zapisuje jego dokładną nazwę, pełną ścieżkę i przyczynę oraz **automatycznie bez pytania losuje inny przeskanowany plik z Workspace**, kontynuując operację.
   - Jeśli wadliwy plik jest oznaczony jako **`Must-include`** lub **`Locked`**, Rollkomat **natychmiast przerywa** montaż albo renderowanie podglądu i wyświetla pełny, **kopiowalny raport diagnostyczny** (zaznaczalne pole statusu + przycisk **`Copy Status / Error`**), abyś wiedział, który dokładnie plik wymaga naprawy.
   - Jeśli lokalny model zwróci ucięty (`finish_reason=length`) lub błędny JSON dla pojedynczego slotu, Rollkomat robi 1 zwartą próbę naprawczą, zapisuje błąd i losuje kolejny klip; przy powtarzających się kolejnych błędach LLM automatycznie sprawdza status LM Studio i przerywa operację z raportem, jeśli serwer lub model przestał odpowiadać.
4. **Ostrzeżenie `Must-include` Overflow:** Jeśli zaznaczyłeś więcej pozycji `Required`, niż mieści się w docelowym czasie rolki, program wyświetli ostrzeżenie z wyborem:
   - **Cancel** — możesz odznaczyć część pozycji lub wydłużyć `Target Duration`.
   - **Generate with Overflow** — program wygeneruje dodatkowe sloty poza docelowym czasem i oznaczy je wyraźną etykietą **`[Overflow]`**, abyś mógł je przejrzeć i ręcznie usunąć niepotrzebne przyciskiem **`Remove Slot`**.
5. **Iteracyjne dopracowywanie (`Lock / Unlock` i `Regenerate Unlocked`):**
   - Zaznacz udane ujęcia jako **Locked**.
   - Kliknij **`Regenerate Unlocked`**. Rollkomat zachowuje zablokowane sloty bez zmian i iteracyjnie losuje nowe ujęcia wyłącznie w odblokowanych miejscach przy zachowaniu `Must-include`, pozycjonowania `Start`/`End` oraz `Min Repeat Gap`.
6. **Szybki podgląd 540p:** Rollkomat składa tymczasowy podgląd `.mp4` w rozdzielczości 540p (`ultrafast`, w `%TEMP%\Rollkomat\preview-<guid>`) z uwzględnieniem orientacji (`9:16`/`16:9`), skalowania (`Fill`/`Fit`) i wyciszonego oryginalnego audio + muzyki `.mp3`. Kliknięcie dowolnego wiersza na liście ujęć natychmiast przewija odtwarzacz do tego miejsca.
7. **Zapis i odczyt projektu (`.rkmproj` v2.0):** Przyciski **Save Project / Load Project** zapisują wspólnie stan Modułu 2 oraz wielościeżkowej osi czasu Modułu 3 w jednym zunifikowanym pliku `.rkmproj` v2.0 (z 100% wsteczną kompatybilnością dla starszych plików `.rkmproj` v1.0).
8. **Przekazanie do edytora (`Send to Video Editor →`):** Tworzy czystą, **jednokierunkową kopię** wygenerowanej rolki z Modułu 2 (`V1` wideo/zdjęcia, `A1` powiązane audio klipów z poszanowaniem wyciszenia, `A2` ścieżka muzyczna `.mp3` z `Audio Start Offset`, pusta ścieżka napisów `T1` oraz siatka beatów BPM) w **Module 3: Video Editor** — bez dwukierunkowej synchronizacji i bez naruszania Modułu 2.

---

## 5A. Moduł 3: Wbudowany Edytor Wideo (`Module 3: Video Editor`)

Moduł 3 wprowadza panoramiczny, wielościeżkowy edytor wideo bezpośrednio do Rollkomatu, budując pełną autonomię montażową bez konieczności otwierania zewnętrznych programów (wdrażany etapowo: **Etap 3A — fundament osi czasu**, **Etap 3B — silnik real-time Opcja B + korekcje na żywo + Auto-Proxy** oraz **Etap 3C — przejścia na żywo, audio fade/crossfade i pitch-preserving WSOLA** są już dostępne; kolejny etap dostarczy **3D — eksport `.mp4` i eksport Modułu 3 do VEGAS z napisami `.png`**).

### Układ panoramiczny NLE (1920×1080)
- **Lewy górny panel — Editor Media Bin:** Kliknij **`+ Media`** lub przeciągaj z Eksploratora Windows pliki wideo, zdjęcia (`.jpg`/`.png`/`.bmp`) i audio (`.mp3`/`.wav`). Elementy z koszyka możesz przeciągnąć myszą wprost na wybraną ścieżkę osi czasu (albo kliknąć dwukrotnie / użyć **`→ Timeline`**). Przycisk **`+ Text`** wstawia klip tekstowy (napis) w miejscu głowicy (playheada), a **`Generate Proxy`** generuje w tle lekkie proxy do płynnego podglądu dla wybranego pliku wideo (zapisywane wyłącznie w `<CacheDir>\proxies\` z oznaczeniem **`[PROXY]`** / **`[PROXY...]`** — plik źródłowy pozostaje nietknięty).
- **Środkowy górny panel — Monitor Podglądu na żywo (Silnik Opcja B):** Napędzany przez **`FFmpeg.AutoGen 8.1` + `SkiaSharp` + `NAudio`**. Kompozytuje wszystkie widoczne warstwy wideo/zdjęć (`V1..Vn`) oraz napisy (`T1..Tn`) w **kolejności warstw VEGAS Pro (Z-Order)** — górna ścieżka przykrywa dolną (`V1` nad `V2`, `T1` nad `T2`, a wszystkie `T*` zawsze nad `V*`) — z obsługą przezroczystości PNG, Picture-in-Picture oraz **Audio Master Clock**, który pilnuje idealnej synchronizacji muzyki z beatami.
  - **Transport i skróty klawiszowe:** **`Play / Pause` (`Space`)**, **`Stop`**, **`Loop`** (pętla), **`⏮ 0:00` (`Home`)**, **`◀ -1f` (`Lewo`)**, **`+1f ▶` (`Prawo`)**, **`⏭ End` (`End`)** oraz klasyczne skróty NLE **`J / K / L`** (przewijanie wstecz / pauza / odtwarzanie 1×–4×). Skróty automatycznie wyłączają się podczas pisania w polach tekstowych, a start odtwarzania w Module 3 automatycznie pauzuje odtwarzacze w Module 2 (i odwrotnie).
  - **Linia telemetrii pod monitorem:** Wyświetla rozdzielczość/FPS projektu, aktywny dekoder (`NVDEC`, `D3D11VA` lub `CPU`), tryb kompozytora Skia, wskaźnik `PROXY`, zmierzony klatkaż na żywo (`fps`) oraz backend audio (`WASAPI` / `WaveOut`). Jeśli brakuje jeszcze bibliotek `FFmpeg 8.1 Shared DLLs`, Rollkomat bezpiecznie przełącza się na tryb podglądu pojedynczych klatek z 3A bez zawieszania aplikacji.
- **Prawy górny panel — Inspektor na żywo (Clip Inspector):**
  - **Edycja na żywo + jeden krok Undo:** Przesuwanie suwaków **Color & Geometry** (`Brightness`, `Contrast`, `Saturation`, `Exposure`, `Temperature`, `Tint`, `Scale`, `Position X`, `Position Y`, `Rotation`, `Opacity`), ustawień **napisów (`Text / Title Overlay`)** (treść, czcionka, rozmiar, kolory hex, **Outline Color**, **Outline Thickness**, pogrubienie, płynna pozycja X/Y 0–100%), **przejść (`Transitions In / Out (Live)`)**, **prędkości (`Speed 0.25x–4.0x`)** oraz **audio (`Volume`, `Mute`, `Fade In`, `Fade Out`, `Fade Curve`)** natychmiast odświeża podgląd, zapisując **pojedynczy krok Undo** po puszczeniu suwaka lub opuszczeniu pola.
  - **Przejścia na żywo (`Transitions In / Out` dla Wideo, Zdjęć i Napisów `T1..Tn`):** Obsługuje wszystkie **11 typów przejść** (`Crossfade`, `FadeToBlack`, `FadeToWhite`, `SlideLeft/Right/Up/Down`, `WipeLeft/Right`, `ZoomIn`, `ZoomOut`) z niezależnymi suwakami **`In Duration`** i **`Out Duration`** (`0.1–5.0 s`), przyciskiem **`Use Default`** oraz akcjami zbiorczymi na ścieżce: **`Apply to All Cuts`** (nakłada przejście na wszystkie cięcia na ścieżce w 1 kroku Undo) i **`Clear Track`**. Na stykowych cięciach do bitu przejście jest wycentrowane dokładnie na punkcie cięcia (`[T - D/2 .. T + D/2]`) z wykorzystaniem zapasu materiału (handle) i płynnym zamrożeniem skrajnej klatki, gdy krótki klip nie ma zapasu — bez przesuwania rytmu; nasunięcie klipu na poprzedni tworzy zakładkę w stylu VEGAS Pro (automatyczny `Crossfade` lub wybrany efekt); krawędzie samotne i napisy `T1..Tn` animują się płynnie z zachowaniem przezroczystości alpha nad niższymi warstwami.
  - **Audio `Fade In / Out`, krzywe głośności i bezprzesunięciowy `Audio Crossfade`:** Precyzyjne, pozbawione trzasków wyciszenia **`Fade In`** / **`Fade Out`** (obliczane próbka po próbce) z wyborem krzywej **`Fade Curve`** (**Smooth S-Curve**, **Equal-Power** lub **Linear**). Nasunięcie dwóch klipów audio na tej samej ścieżce `A*` automatycznie uruchamia stałomocowy **Equal-Power Audio Crossfade** (znacznik **`X`** bez spadku głośności `-3 dB`). Przyciski **`Crossfade Cut`** i **`Crossfade Track`** tworzą zakładki crossfade na zapasach materiału (`±D/2`) bez przesuwania wideo i bez utraty synchronizacji (lub nakładają mikro-fade antytrzaskowy, gdy brakuje zapasu).
  - **Prędkość przyjazna rytmowi (`Speed 0.25x–4.0x`) i Stereo WSOLA:** Zmiana `Speed` zachowuje stałe okno czasowe klipu (`Duration`) na osi, aby nie rozjeżdżać cięć na beatach (skraca długość wyłącznie wtedy, gdy przyspieszenie sięga końca pliku źródłowego). Gdy w `Video Editor Settings` wybrano **Pitch-Preserved Time Stretch (WSOLA)**, dźwięk o zmienionej prędkości zachowuje naturalną wysokość tonu w całym zakresie `0.25x–4.0x` (bez efektu „wiewiórki”). Pola liczbowe `Start (s)` i `Duration (s)` zatwierdzają się przez `Enter`, opuszczenie pola lub przycisk **`Apply Inspector Changes`**. Brakujące na dysku pliki są bezpiecznie oznaczane jako **`[OFFLINE]`** bez zawieszania aplikacji.
- **Dolny panel — Interaktywna wielościeżkowa oś czasu:**
  - **Dynamiczne ścieżki (`+ Video Track`, `+ Audio Track`, `+ Text Track`):** Nagłówek każdej ścieżki zawiera klikalne przyciski **`M`** (Mute), **`S`** (Solo), **`L`** (Lock) oraz **`×`** (Usuń ścieżkę).
  - **Edycja myszą, narożne uchwyty Fade i skróty klawiszowe:** Przeciągaj klipy w czasie i między zgodnymi odblokowanymi ścieżkami; przeciągaj **dolną część lewej/prawej krawędzi klipu**, aby go przyciąć (z twardym zabezpieczeniem zakresu pliku źródłowego); przeciągaj **górny lewy / górny prawy narożnik klipu** (styl VEGAS Pro), aby na żywo regulować `Fade In/Out` (na audio) lub `Transition In/Out` (na wideo/zdjęciach/napisach — automatycznie włączając `Crossfade` z `None` i czyszcząc przy `0 s`), widząc bezpośrednio na osi krzywe fade, wstęgi przejść oraz zakładki **`X`**; naciśnij **`S`** (`Split`), aby przeciąć klip pod playheadem; **`Delete`**, aby usunąć klip z osi; **`Ctrl+Z` / `Ctrl+Y`** dla cofania/ponawiania (`Undo`/`Redo`); **`Ctrl + rolka myszy`** do przybliżania/oddalania osi; **`rolka myszy`** do przewijania w poziomie.
  - **Snap to Beats i Ripple Edit:** Gdy projekt ma siatkę beatów (przekazaną z Modułu 2), na osi rysują się półprzezroczyste linie rytmiczne ułatwiające przyciąganie cięć; tryb **Ripple Edit** automatycznie dosuwa kolejne klipy na ścieżce po usunięciu lub przycięciu prawej krawędzi.

---

## 5B. Zakładka `Video Editor Settings` — Przenośność (Standalone), Shared DLLs i Profile Sprzętowe

Wszystkie opcje wydajnościowe, cache proxy, przenośności i sprzętu dla Modułu 3 zostały zgrupowane w osobnej zakładce **`Video Editor Settings`**:

- **Profile sprzętowe 1 kliknięciem:**
  - **`⚡ RTX 3060 / High Perf`:** Ustawienia zoptymalizowane pod nowoczesne karty NVIDIA (podgląd `720p`, `Match Project FPS`, dekodowanie `CUDA / NVDEC`, bufor `1024 MB`, audio WASAPI `50 ms`, eksport `NVENC H.264`).
  - **`🛡 Legacy GPU / GT 540M Safe`:** Bezpieczny profil z fallbackiem CPU dla starszych laptopów i kart bez NVENC / sprzętowego HEVC (podgląd `360p Draft`, limit `15 FPS`, dekoder `Software CPU Only`, raster CPU Skia, **włączone automatyczne proxy dla klipów 4K / HEVC**, bufor `WaveOut 150 ms`, eksport `CPU libx264`).
- **Auto-Proxy i zarządzanie cache proxy:**
  - Po włączeniu opcji **Auto-generate lightweight playback proxies for 4K / HEVC clips** Rollkomat automatycznie generuje w tle lekkie proxy H.264 dla klipów `>= 2160p` lub z kodekiem HEVC/H.265 wyłącznie w `<CacheDir>\proxies\` (finalny eksport zawsze korzysta z oryginałów). Bieżąca zajętość dysku w MB oraz przycisk **`Clear Proxy Cache`** pozwalają w dowolnym momencie bezpiecznie wyczyścić sam folder proxy.
- **Polityka dźwięku przy zmianie prędkości (`Speed != 1.0x`):** Wybierz **`Auto-Mute Original Audio when Speed != 1.0x`** (zalecane przy rolkach z muzyką) lub **`Pitch-Preserved Time Stretch (Real-Time Stereo WSOLA)`** (czysto C#-owy real-time time-stretch zachowujący wysokość tonu w całym zakresie `0.25x–4.0x` bez dodatkowych bibliotek natywnych).
- **Maksymalnie prosty setup `FFmpeg 8.1 Shared DLLs` i przenośność (Portable):**
  - Rollkomat szuka `ffmpeg.exe`, `ffprobe.exe` oraz dopasowanych ABI bibliotek **`FFmpeg 8.1 Shared DLLs`** (`avcodec-62.dll`, `avformat-62.dll`, `avutil-60.dll`, `swscale-9.dll`, `swresample-6.dll`) najpierw lokalnie w **`<AppDir>\ffmpeg\`**, potem w ścieżce ręcznej z ustawień, następnie w `%LocalAppData%\Rollkomat\ffmpeg-shared\`, a na końcu w systemowym `PATH`.
  - Kliknij **`Download FFmpeg 8.1 Shared DLLs`**, aby pobrać oficjalne archiwum `BtbN/FFmpeg-Builds` prosto do katalogu docelowego (zawsze poprzedzone oknem potwierdzenia z dokładnym adresem URL i ścieżką oraz ochroną przed Zip-Slip), ALBO uruchom `powershell -ExecutionPolicy Bypass -File .\scripts\setup-tools.ps1 -PortableOutputDir "<AppDir>"`, aby przygotować gotowy katalog przenośny na inny komputer.
  - Opcja **Prefer portable `<AppDir>\cache\`** utrzymuje cache/proxy obok aplikacji, a utworzenie pustego pliku **`portable.mode`** obok `Rollkomat.App.exe` sprawia, że również `local-settings.json` zapisuje się lokalnie w `<AppDir>\data\`.
- **Diagnostyka silnika:** Przycisk **`Check Video Engine & Portable Tools`** weryfikuje binaria FFmpeg/FFprobe, zgodność ABI bibliotek FFmpeg 8.1 Shared DLLs, rozmiar cache proxy oraz flagi D3D11VA/CUDA/NVENC i pozwala zastosować rekomendowany profil przyciskiem **`Apply Recommended Profile`**.

---

## 6. Eksport i import do VEGAS Pro 19

Po zaakceptowaniu montażu kliknij **`Export to VEGAS Pro 19`**. Domyślny katalog eksportu to `%LocalAppData%\Rollkomat\Exports\<NazwaProjektu>_VEGAS.<ext>` (możesz wybrać inny folder; program blokuje przypadkowe nadpisanie oryginalnych mediów, sidecarów `.rollkomat.json` oraz plików `.rkmproj`).

> Jeśli na osi czasu nadal znajdują się nieusunięte sloty `[Overflow]`, program przed eksportem wyświetli okno wyboru: **Export All** (eksportuj wszystko), **Skip Overflow** (pomiń nadmiarowe sloty) lub **Cancel**.

### Porównanie 4 formatów eksportu

| Format | Rozszerzenie | Najlepszy do… | Obsługa zdjęć (`.jpg`/`.png`/`.bmp`) | Wyciszone audio oryginału (`A1`) + muzyka (`A2`) | Polskie znaki w ścieżkach | Jak otworzyć w VEGAS Pro 19? |
|---|---|---|---|---|---|---|
| **VEGAS Pro Text EDL** *(domyślny)* | `.txt` | Natywny 30-kolumnowy format VEGAS Pro (bezpośrednie ścieżki dyskowe i pełna długość uchwytów klipu) | **Tak** | **Tak** (`SustainGain=0.000000` dla `A1`) | **Tak** (natywne UTF-8) | `File -> Open...` (wybierz plik `.txt`) |
| **FCP7 / Premiere XML (`xmeml` v4)** | `.xml` | Uniwersalny eksport NLE bez Pythona | **Tak** | **Tak** (`A1` wyciszone, `A2` aktywne) | **Tak** (kodowanie RFC-3986 UTF-8) | `File -> Import -> Premiere/After Effects (*.prproj, *.xml)...` |
| **AAF (przez `pyaaf2`)** | `.aaf` | Profesjonalna wymiana między NLE (tylko linki zewnętrzne — bez kopiowania 4K) | **Tak** | **Tak** (z notą o kompatybilności `.mp3`) | **Tak** (`file:///...`) | `File -> Import -> AAF...` |
| **CMX 3600 EDL** | `.edl` | Klasyczna prosta lista cięć wideo | **Ograniczona** *(ostrzeżenie)* | **Ograniczona** *(ostrzeżenie)* | **Ograniczona** *(zalecane ASCII)* | `File -> Open...` lub import EDL |

### Układ ścieżek i bezpieczeństwo w VEGAS Pro 19
- **Ścieżka `V1`:** Wszystkie ujęcia wideo oraz zdjęcia statyczne.
- **Ścieżka `A1`:** Oryginalny dźwięk powiązany z klipami wideo — domyślnie **wyciszony** (jeśli opcja wyciszenia jest włączona). Klipy bez ścieżki audio (wykrywane automatycznie przez `ffprobe`) oraz zdjęcia nie tworzą pustych zdarzeń na `A1`.
- **Ścieżka `A2`:** Aktywna ścieżka muzyczna `.mp3` przycięta od zadanego `Audio Start Offset`.
- **Ochrona przed „Media Out of Bounds”:** Przed eksportem `ffprobe` weryfikuje realny czas trwania każdego pliku. Rollkomat pilnuje, by `SourceOut <= czas_trwania_klipu` — jeśli klip jest krótszy niż slot na siatce bitów, zostawi czystą przerwę do następnego bitu zamiast generować błąd w VEGAS Pro 19.
- **Kod czasowy (Timecode):** Wszystkie 8 obsługiwanych klatkaży (`23.976`–`60`) korzysta z jednolitego standardu **Non-Drop-Frame (NDF)**.

Po zakończeniu eksportu pojawi się podsumowanie z liczbą wyeksportowanych zdarzeń, ewentualnymi ostrzeżeniami formatowymi oraz przyciskiem **`Open Export Folder`**.

---

## 7. Jak Rollkomat rozmawia z lokalnym AI? (Prompty i Schematy JSON)

To jedna z najważniejszych cech Rollkomat: **Ty piszesz zwykłym językiem (np. po polsku), a aplikacja opakowuje Twoje polecenie w rygorystyczną strukturę techniczną**, aby lokalny model AI zwrócił w 100% przewidywalne dane w formacie **JSON**, które program potrafi zamienić na oś czasu w VEGAS Pro 19.

### Dlaczego istnieją dwa poziomy promptów?

Każde zapytanie wysyłane do lokalnego serwera (`/v1/chat/completions`) składa się z dwóch wiadomości:
1. **System Prompt (`Master Skill Prompt`)** — ukryta „instrukcja dla profesjonalnego asystenta”, która definiuje rolę AI, wymusza odpowiedzi w czystym JSON i zakazuje dopisywania komentarzy czy znaczników Markdown. Możesz ją podejrzeć i edytować w zakładce **LM Studio Settings**.
2. **User Prompt** — dynamiczna wiadomość budowana przez Rollkomat w locie, łącząca Twój własny opis z metadanymi technicznymi (rozdzielczość, FPS, timecode, BPM, katalog klipów) oraz (w Module 1) załączoną klatką obrazu.

> **Dlaczego AI zawsze odpowiada po angielsku, nawet jeśli piszesz prompt po polsku?**
> Lokalne modele AI (szczególnie 7B–14B mieszczące się w 12 GB VRAM) znacznie dokładniej trzymają się schematu JSON i precyzyjniej rozumieją terminologię filmową po angielsku. Dlatego Moduł 1 wymusza zapis wszystkich opisów w `.rollkomat.json` po angielsku — dzięki temu Moduł 2 otrzymuje czysty, spójny materiał do planowania montażu.

---

### Etap 1A — Analiza pojedynczej klatki (Moduł 1, Vision LLM)

#### Co Rollkomat wysyła do modelu?
- **System Prompt:** `FrameAnalysisSystemPrompt` (rola: *professional video logging analyst*, zakaz zmiany kluczy JSON, wymóg języka angielskiego).
- **User Prompt (tekst + załączony obrazek JPEG max 1024 px):**

```text
Clip file: koncert_01.mp4
Resolution: 3840x2160 (hevc, 30 fps)
Sampled frame #120 at 4.0s (timecode 00:00:04:00)
User scanning focus: Szukaj dynamicznych ujęć ze sceny i dobrego światła

Analyze the attached image frame and return ONLY the required JSON object in English.
```

#### Czego Rollkomat oczekuje w odpowiedzi (JSON)?

```json
{
  "visual_description": "Wide shot of a rock guitarist illuminated by blue and magenta stage spotlights with crowd silhouettes in the foreground.",
  "editor_notes": "Strong match for dynamic concert lighting; crisp focus on performer, ideal for high-energy beat cuts.",
  "sharpness_score": 5,
  "motion_level": "dynamic"
}
```

| Pole JSON | Typ i dozwolone wartości | Znaczenie |
|---|---|---|
| `visual_description` | niepusty tekst (EN) | Faktyczny opis tego, co widać w kadrze (obiekty, akcja, światło, kadr, otoczenie). |
| `editor_notes` | niepusty tekst (EN) | Praktyczna notatka dla montażysty: dopasowanie do promptu, ostrość, nastrój, przydatność do cięcia. |
| `sharpness_score` | liczba całkowita `1`–`5` | Ocena ostrości (`1` = rozmazane/nieużyteczne, `3` = akceptowalne, `5` = idealnie ostre). |
| `motion_level` | `"static"` \| `"slow"` \| `"medium"` \| `"dynamic"` | Poziom ruchu w kadrze / ruchu kamery. |

---

### Etap 1B — Podsumowanie całego klipu (Moduł 1)

Po przeanalizowaniu wszystkich wybranych klatek danego pliku, Rollkomat wysyła **jedno lekkie zapytanie tekstowe** z listą zalogowanych klatek (bez wysyłania obrazków).

#### Co Rollkomat wysyła?
- **System Prompt:** `ClipSummarySystemPrompt` (rola: *lead assistant video editor*).
- **User Prompt:** Metadane klipu, Twój prompt skanowania oraz zwarta lista opisów wszystkich przeanalizowanych klatek (`timecode`, `sharpness`, `motion`, opis i notatki).

#### Czego Rollkomat oczekuje w odpowiedzi (JSON)?

```json
{
  "clip_summary": "High-energy concert footage featuring a guitarist under vibrant blue and magenta stage lights. The camera pans smoothly across the illuminated crowd before returning to a sharp close-up of the performer.",
  "overall_editor_notes": "Best usable segment is between 00:00:04:00 and 00:00:09:00 where focus is razor sharp. Avoid the first second due to camera shake.",
  "tags": ["concert", "guitarist", "stage-lights", "dynamic", "crowd"]
}
```

> Jeśli lokalny model nie zwróci poprawnego podsumowania klipu, Rollkomat użyje bezpiecznego **deterministycznego mechanizmu zapasowego (fallback)** zbudowanego z najlepszych zalogowanych klatek, więc skanowanie nie przepadnie.

---

### Etap 2 — Planowanie osi czasu rolki (Moduł 2, Text LLM)

W Module 2 model tekstowy **nie ogląda już filmów** — otrzymuje precyzyjny, kompaktowy brief montażowy.

#### Co Rollkomat wysyła?
- **System Prompt:** `ReelAssemblySystemPrompt` (rola: *senior short-form video editor*, nakaz używania wyłącznie krótkich identyfikatorów `C01`, `IMG01`, zakaz przekraczania długości klipu, poszanowanie `MUST_INCLUDE`, `Locked slots` i `Minimum Clip Repeat Gap`).
- **User Prompt** złożony z 5 sekcji:
  1. `=== REEL PROJECT PARAMETERS ===` — nazwa projektu, docelowa długość, orientacja, FPS, BPM (z wyliczonym czasem 1 bitu), `Beat Offset`, `Cut Cadence`, `Minimum Clip Repeat Gap`.
  2. `=== EDITORIAL PROMPT ===` — Twoja instrukcja montażowa.
  3. `=== SLOT PLAN ===` — wyliczona siatka slotów na osi czasu.
  4. `=== LOCKED SLOTS ===` *(tylko przy `Regenerate Unlocked`)* — lista zablokowanych ujęć, których AI nie wolno ruszać.
  5. `=== AVAILABLE ASSET CATALOG ===` — **kompaktowy katalog zasobów** z krótkimi ID (`C01`, `C02`, `IMG01`), zaprojektowany tak, by zmieścić się w limicie pamięci karty graficznej (budżet ok. **24 000 znaków** z automatyczną kompresją liczby klatek na klip `6 -> 3 -> 1 -> 0` przy dużej liczbie plików):

```text
- IMG01 | STILL_IMAGE | name="intro_logo.png" | default_duration=2s | placement=Start [MUST_INCLUDE]
- C01 | VIDEO | name="koncert_01.mp4" | duration=12.4s | 3840x2160 | 30fps | tags=[concert, guitarist, dynamic] [MUST_INCLUDE]
  summary: High-energy concert footage featuring a guitarist under vibrant blue and magenta stage lights.
  editor_notes: Best usable segment is between 00:00:04:00 and 00:00:09:00 where focus is razor sharp.
  @ 4s (sharp=5/5, motion=dynamic): Wide shot of a rock guitarist illuminated by blue and magenta stage spotlights. | Strong match for beat cuts.
```

#### Czego Rollkomat oczekuje w odpowiedzi (JSON)?

```json
{
  "slots": [
    {
      "slot_index": 1,
      "asset_id": "IMG01",
      "duration_beats": 4,
      "source_in_seconds": 0.0,
      "source_out_seconds": 2.0,
      "rationale": "Opening title card placed at Start as requested."
    },
    {
      "slot_index": 2,
      "asset_id": "C01",
      "duration_beats": 4,
      "source_in_seconds": 4.0,
      "source_out_seconds": 6.0,
      "rationale": "Sharp dynamic concert shot matching the first strong beat drop."
    }
  ]
}
```

| Pole slotu | Znaczenie |
|---|---|
| `slot_index` | Kolejny numer ujęcia na osi czasu (`1, 2, 3...`). |
| `asset_id` | Dokładny krótki identyfikator z katalogu (`C01`, `IMG01`). AI nie wolno zmyślać nazw plików ani ścieżek. |
| `duration_beats` | Długość ujęcia wyrażona w uderzeniach muzyki (bitach). |
| `source_in_seconds` | Moment początkowy (w sekundach) wycinany z oryginalnego klipu (`0.0` dla zdjęć). |
| `source_out_seconds` | Moment końcowy wycinany z klipu (musi spełniać `0 <= SourceIn < SourceOut <= czas_trwania_klipu`). |
| `rationale` | Krótkie uzasadnienie po angielsku, dlaczego montażysta AI wybrał właśnie to ujęcie. |

---

### Automatyczna naprawa błędów (1-Shot JSON Repair Retry) i walidacja w C#

Lokalne modele AI potrafią czasem dopisać tekst przed JSON-em, zapomnieć przecinka albo podać `source_out_seconds` dłuższy niż klip. Rollkomat chroni Cię na trzech poziomach:
1. **Parser defensywny:** Usuwa ewentualne bloki Markdown (```` ```json ````) i weryfikuje wszystkie typy pól oraz zakresy liczb.
2. **Automatyczna próba naprawcza (1-shot retry):** Jeśli odpowiedź jest uszkodzona lub nie przejdzie walidacji, Rollkomat automatycznie wysyła drugą wiadomość z dokładnym opisem błędu i fragmentem poprzedniej odpowiedzi, prosząc model o zwrócenie poprawnego JSON-a.
3. **Deterministyczne reguły w C#:** Program sam pilnuje, aby zablokowane ujęcia (`Locked`) pozostały identyczne podczas `Regenerate Unlocked`, przycina zakresy do realnej długości klipów i weryfikuje odstęp `Minimum Clip Repeat Gap`.

### Jak bezpiecznie edytować Master Prompty w `LM Studio Settings`?

W zakładce **LM Studio Settings** możesz dostosować wszystkie 3 prompty systemowe do własnego stylu montażu (np. kazać AI faworyzować ujęcia z ludźmi, statyczne kadry albo określony styl opisów).

> **Zasada bezpieczeństwa przy edycji Master Promptów:**
> - **MOŻESZ** dopisywać wskazówki stylistyczne (np. *„Prioritize warm golden-hour shots and smiling faces”*, *„Prefer slower, cinematic pacing”*).
> - **NIE USUWAJ** ani **NIE ZMIENIAJ** nazw wymaganych kluczy JSON (`visual_description`, `editor_notes`, `sharpness_score`, `motion_level`, `clip_summary`, `overall_editor_notes`, `tags`, `slots`, `slot_index`, `asset_id`, `duration_beats`, `source_in_seconds`, `source_out_seconds`, `rationale`) oraz reguły zwracania wyłącznie czystego obiektu JSON.
> - Jeśli coś przestanie działać po eksperymentach, kliknij **`Reset to Default`**, aby natychmiast przywrócić fabryczny, przetestowany prompt.

---

## 8. Słowniczek pojęć technicznych (dla początkujących montażystów)

- **Non-Destructive (nieniszcząca edycja):** Praca na metadanych i referencjach do plików bez jakiejkolwiek ingerencji w oryginalne nagrania.
- **Sidecar JSON (`.rollkomat.json`):** „Plik towarzyszący” zapisywany obok oryginalnego klipu wideo. Przechowuje wyniki analizy AI, dzięki czemu klip wystarczy przeskanować raz.
- **Frame Sampling (próbkowanie klatek):** Wyciąganie pojedynczych klatek w stałych odstępach czasu (np. co 2 sekundy) zamiast przesyłania całego strumienia wideo do modelu AI.
- **FPS (Frames Per Second) / Timebase:** Liczba klatek wyświetlanych w ciągu sekundy (np. `25`, `30`, `60`). Zgodność FPS w Rollkomat i VEGAS Pro 19 zapewnia płynny obraz bez „szarpania” na cięciach.
- **NDF Timecode (Non-Drop-Frame):** Zapis czasu w formacie `GG:MM:SS:KK` (godziny:minuty:sekundy:klatki), w którym żadne numery klatek nie są pomijane.
- **BPM (Beats Per Minute):** Tempo utworu muzycznego — liczba uderzeń rytmicznych na minutę.
- **Beat Grid & Beat Offset:** Siatka czasowa wyznaczająca dokładne momenty uderzeń muzyki; `Beat Offset` przesuwa całą siatkę w prawo, aby trafić dokładnie w pierwszy mocny bit utworu.
- **Cut Cadence:** Rytm cięć wyrażony liczbą bitów na jedno ujęcie (np. `4 beats` = zmiana ujęcia co 4 uderzenia).
- **Fill (Center Crop) vs Fit (Letterbox):** Dwa sposoby dopasowania obrazu o innych proporcjach. *Fill* powiększa obraz tak, by wypełnił cały ekran (przycinając krawędzie); *Fit* zmniejsza obraz, by cały był widoczny (z czarnymi pasami).
- **Min Repeat Gap:** Minimalna liczba sekund, jaka musi upłynąć na osi czasu, zanim ten sam klip wideo zostanie użyty ponownie.
- **Overflow Slot (`[Overflow]`):** Dodatkowe ujęcie dopisane poza docelową długością rolki, gdy zaznaczyłeś więcej pozycji `Must-include`, niż mieściło się w bazowej siatce.
- **Model Guard / VRAM:** Mechanizm automatycznego wyładowywania i ładowania modeli w LM Studio, chroniący pamięć karty graficznej (VRAM) przed przepełnieniem.
- **Windows DPAPI:** Wbudowany w system Windows mechanizm szyfrowania danych powiązany z Twoim kontem użytkownika — używany do bezpiecznego przechowywania tokena LM Studio.
- **Z-Order (kolejność nakładania warstw):** Zasada pierwszeństwa ścieżek podczas kompozytowania wielowarstwowego. Moduł 3 stosuje konwencję VEGAS Pro: górna ścieżka przykrywa dolną (`V1` nad `V2`, `T1` nad `T2`, a wszystkie ścieżki tekstowe `T*` zawsze leżą nad ścieżkami wideo `V*`).
- **Audio Master Clock:** Zegar wzorcowy odtwarzania oparty na strumieniu dźwięku — muzyka nigdy nie rwie i trzyma synchronizację z beatami; przy dużym obciążeniu sprzętu wideo bezpiecznie pomija nadmiarowe klatki podglądu zamiast zatrzymywać audio.
- **Plik Proxy (Playback Proxy):** Lekka, tymczasowa kopia H.264 z gęstymi klatkami kluczowymi zapisywana wyłącznie w `<CacheDir>\proxies\` w celu płynnego montażu ciężkiego materiału 4K/HEVC na starszych laptopach — oryginały są zawsze nietknięte i używane podczas finalnego eksportu.
- **Uchwyty materiału (Media Handles):** Niewykorzystane klatki pliku źródłowego przed punktem `Source In` (head handle) lub po punkcie `Source Out` (tail handle), pozwalające płynnie miksować przejścia wideo i audio crossfade na cięciu do bitu bez przesuwania klipów z siatki muzycznej.
- **Equal-Power Crossfade:** Krzywa przejścia audio oparta na funkcjach sinus/cosinus (`sin² + cos² = 1`), utrzymująca stałą odczuwalną głośność w środku przenikania dwóch klipów (zamiast spadku `-3 dB` typowego dla krzywej liniowej).
- **WSOLA (Waveform Similarity Overlap-Add):** Algorytm rozciągania czasu audio w czasie rzeczywistym (`0.25x–4.0x`), który łączy fazowo dopasowane fragmenty fali dźwiękowej, dzięki czemu mowa i muzyka zachowują naturalną wysokość tonu mimo zmiany tempa.

---

## 9. Rozwiązywanie typowych problemów (Troubleshooting)

| Problem | Prawdopodobna przyczyna | Rozwiązanie |
|---|---|---|
| **Błąd połączenia z LM Studio** | Lokalny serwer w LM Studio nie jest uruchomiony lub ma inny port / włączony token. | Włącz Local Server w LM Studio, sprawdź `Base URL` (zwykle `http://localhost:1234/v1`) i ewentualnie wpisz `API Bearer Token`, a następnie kliknij `Test Connection & Load Models`. |
| **Błąd ładowania modelu / brak VRAM** | Karta graficzna ma za mało wolnej pamięci dla wybranego modelu lub w LM Studio załadowano inny duży model. | Wybierz lżejszy model (np. kwantyzacja Q4/Q5), upewnij się, że LM Studio obsługuje endpointy `/api/v1/models/load`, i zamknij inne aplikacje mocno obciążające GPU. |
| **AI często zwraca błędny JSON** | Zbyt mały/słaby model lub uszkodzony Master Prompt w Settings. | Kliknij `Reset to Default` w **LM Studio Settings** przy odpowiednim prompcie lub wybierz mocniejszy model (np. 7B+ dobrze radzący sobie z JSON). |
| **Brak FFmpeg lub błąd `pyaaf2`** | Nie uruchomiono skryptu konfiguracji narzędzi towarzyszących. | Uruchom `powershell -ExecutionPolicy Bypass -File .\scripts\setup-tools.ps1`, a następnie sprawdź status przyciskiem `Check Python / pyaaf2` w Settings. |
| **Moduł 3 działa w trybie Fallback / nie uruchamia odtwarzania real-time** | Brakuje dopasowanych bibliotek `FFmpeg 8.1 Shared DLLs` (`avcodec-62.dll` itd.) lub w katalogu leży niezgodna wersja FFmpeg. | Otwórz **`Video Editor Settings`** i kliknij **`Download FFmpeg 8.1 Shared DLLs`** (albo uruchom `.\scripts\setup-tools.ps1`), a następnie sprawdź status przyciskiem **`Check Video Engine & Portable Tools`**. |
| **Klipy w Module 2 są wyszarzone (`Not analyzed`)** | Te filmy nie mają jeszcze pliku `<klip>.rollkomat.json`. | Kliknij `Analyze Missing Clips` w Module 2 (lub przeskanuj folder w Module 1). |
| **W VEGAS Pro 19 słychać tylko muzykę, brak dźwięku z klipów** | Włączona była domyślna opcja `Mute original clip audio (keep tracks)`. | To zamierzone zachowanie! Oryginalna ścieżka audio jest zachowana na torze `A1` jako wyciszona — możesz ją odciszyć bezpośrednio w VEGAS Pro 19. |
