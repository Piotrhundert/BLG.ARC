# BLG.ARC – testy odbiorowe ARC_021–027

Uruchamiaj na kopii bazy, nigdy na danych produkcyjnych. Każdy etap musi przejść kompilację i próbę uruchomienia przed kolejnym. Nie wracaj do wcześniejszego kodu bez przywrócenia zgodnej kopii bazy.

## Automatyczny test SQL
Z katalogu rozwiązania: `python Testy_ARC_027/test_sqlite.py .` (Python 3.11+ i SQLite z JSON/MATERIALIZED CTE). Test używa wyłącznie bazy w pamięci, bez danych BLG. Test sprawdza SQL, ograniczenia i widoki; nie wykonuje serwisów C# ani interfejsu Razor.

## Testy manualne – Visual Studio / .NET 10

- [ ] Zbuduj całe rozwiązanie (Ctrl+Shift+B) po każdej paczce.
- [ ] W Baza danych sprawdź wersję schematu i integralność; porównaj liczby istniejących wierszy i przyjęć z kopią.
- [ ] ARC_021: nowy profil, brak pewnego wpisu BLG, przeniesienie dokładnie raz, ilość fizyczna pusta, ponowna synchronizacja.
- [ ] ARC_021: kandydat po trackingu / VRET z konfliktem konta nie pojawia się jako pewny brak w BLG.
- [ ] ARC_022: dla zakończonych dostaw z różnicą ilości / EAN utwórz DISPUTE na właściwym rynku, zarejestruj numer, zamknij z uzasadnieniem.
- [ ] ARC_022: sprzeczność Summary/Items i brak przesyłki blokują automatyczną kwalifikację.
- [ ] ARC_023: wyszukiwanie pełnego numeru listu, także z zerem na początku, wiele profili, nieznany numer.
- [ ] ARC_023: zgodne EAN, PO, ilość, wszystkie trzy potwierdzenia; niezgodne dane nie przechodzą.
- [ ] ARC_024: wprowadź numer ręcznie wystawionej korekty, nie dopuść do ponownego rozliczenia ani ponownego numeru.
- [ ] ARC_024–025: zmień źródło, dodaj faktyczną nową partię po przygotowaniu korekty; wymuś ponowną weryfikację.
- [ ] ARC_025: uzgodnij pokrycie identycznego Excel i ARC, nie dodawaj ilości; odrzuć sprzeczne ilości i dane.
- [ ] ARC_025: ponowny import identycznych raportów nie tworzy duplikatów ani nowych aktywnych spraw.
- [ ] ARC_026: sprawdź 6 kafelków, filtr rynku, okresy 7/14/30, dane rzeczywiste i stan pusty.
- [ ] ARC_026: przejścia do właściwego modułu, rzeczywisty import zbiorczy i status błędu.
- [ ] Regresja: wszystkie raporty Vendor, deduplikacja, archiwizacja, kartoteka, Excel, stara ewidencja, przyjęcie tymczasowe i dostawa częściowa.
- [ ] Restart zachowuje powiązania, historię, zgłoszenia i korekty.
- [ ] Sprawdź zmianę lokalizacji bazy oraz odtworzenie kopii.

## Granice tego wydania
Nie wdraża API Amazon ani SOFTLAB, automatycznego wystawiania dokumentu, finansowych reguł cen i walut, automatycznej obsługi niedostarczonych całych listów ani wieloużytkownikowego uwierzytelniania. Excel-only bez udokumentowanego fizycznego przyjęcia pozostaje do weryfikacji. Jeśli raport nie przypisuje wszystkich pozycji do konkretnych listów, korekta jest blokowana. Podpowiedź nie jest dowodem. Aktualizacja między modułami po odczycie, wejściu lub odświeżeniu; brak push do innych otwartych kart.
