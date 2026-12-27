# Windows-Client: manuelle Checkliste (Explorer)

Die automatischen Tests decken Kern, Platzhalterlogik und die Cloud-Files-Anbindung ab (Letztere als Dateisystem-Tests mit `attrib`, ohne Explorer-Oberfläche). Alles unten kann nur am Rechner mit angemeldetem Benutzer geprüft werden. Die Liste ist noch **nicht** durchlaufen.

So nutzt du die Liste:
- Jeder Punkt nennt die Schritte, das **erwartete Ergebnis** und ein Kästchen zum Abhaken.
- Weicht etwas ab: Nummer notieren, was du gesehen hast, Screenshot und die Protokolle aus `%LOCALAPPDATA%\Synclet\logs\` anhängen.
- Punkte mit **(Regel)** prüfen bewusst getroffene Entscheidungen, die in der Praxis bestätigt werden müssen.

Voraussetzung: Windows 10 2004 oder neuer (x64), installierte Vorschau-Version (siehe `apps/desktop/README.md`), ein Test-Server mit zwei Konten (Administrator `admin`, normaler Benutzer `anna`), mindestens zwei Bereiche für `anna` (Meine Dateien und ein Team-Bereich) und ein dritter Bereich, den du später entziehen kannst. Optional ein externer Speicher.

## Vorbereitung

- [ ] **0.1 Frisch installieren, erster Start schreibt ein Protokoll.** Setup ausführen, Synclet starten.
  - Erwartet: Tray-Symbol erscheint, und unter `%LOCALAPPDATA%\Synclet\logs\synclet-JJJJMMTT.log` steht schon eine Zeile (Start).
  - Bei Abweichung: Start ohne Fenster und ohne Protokollzeile (ein stilles Beenden beim ersten Start nach der Installation wurde einmal beobachtet). Bitte genau notieren: Zeitpunkt, ob der Prozess in der Aufgabenliste steht, ob `%TEMP%\Synclet-logs` existiert, und Ereignisanzeige (Anwendung) prüfen.
- [ ] **0.2 Anmelden.** Server-Adresse eingeben, im Browser anmelden.
  - Erwartet: Fenster schließt sich, das Konto erscheint im Tray-Menü, im Explorer-Navigationsbereich erscheint „Synclet – `<name>@<host>`".

## Explorer-Eintrag und Symbole

- [ ] **1.1 Navigationseintrag.** Explorer öffnen.
  - Erwartet: Eintrag „Synclet – `<name>@<host>`" mit Synclet-Symbol im Navigationsbereich. Darin ein Ordner je Bereich mit dem Anzeigenamen.
- [ ] **1.2 Statussymbole.** Ordner öffnen, Dateien ansehen, eine Datei öffnen, eine Datei mit „Immer auf diesem Gerät behalten" markieren.
  - Erwartet: Nicht geladene Dateien zeigen die Wolke, geöffnete Dateien einen grünen Haken, dauerhaft behaltene einen ausgefüllten grünen Haken. Der Status „Synchronisiert" erscheint nach dem Hochladen.
- [ ] **1.3 Auf der Kontoebene wird nichts synchronisiert.** In „Synclet – …" direkt eine neue Datei oder einen Ordner anlegen (Strg+N, Kopieren). Danach eine vorhandene Datei aus einem Bereichsordner auf die Kontoebene ziehen.
  - Erwartet: Das Anlegen wird nicht verhindert: die neue Datei bleibt nur lokal, wird nicht hochgeladen, und das Fenster zeigt dazu ein Problem („Auf der obersten Ebene …"). Das Verschieben der vorhandenen Datei auf die Kontoebene wird verweigert (sie bleibt im Bereich). Auf dem Server entsteht nichts.
- [ ] **1.4 Ordner werden bei Bedarf geladen.** Neuen Ordner mit vielen Unterordnern im Web anlegen, im Explorer erst den Bereich, dann den Ordner öffnen.
  - Erwartet: Inhalt erscheint beim Öffnen ohne merkliche Wartezeit auch bei großen Ordnern. Nicht geöffnete Ordner werden nicht vorab geladen.

## Öffnen, Immer behalten, Speicher freigeben

- [ ] **2.1 Öffnen.** Eine nicht geladene Datei (ca. 50 MB) doppelklicken.
  - Erwartet: Die Datei lädt, öffnet sich, der Inhalt stimmt (Vergleich mit dem Web).
- [ ] **2.2 Fortschrittsbalken.** Eine große Datei (mindestens 500 MB) öffnen oder kopieren.
  - Erwartet: Explorer zeigt beim Laden einen sinnvollen Fortschrittsbalken (kein Springen auf 100 % am Anfang). Abbrechen im Kopierdialog bricht sauber ab und lässt die Datei als Wolke zurück.
- [ ] **2.3 „Immer auf diesem Gerät behalten" an einer Datei.** Rechtsklick auf eine Wolken-Datei, Menüpunkt wählen.
  - Erwartet: Datei wird geladen und trägt das „immer behalten"-Symbol. Sie bleibt nach Neustart geladen.
- [ ] **2.4 „Immer auf diesem Gerät behalten" an einem Ordner (tief).** Einen Ordner mit mehreren Ebenen, die du nie geöffnet hast, markieren.
  - Erwartet: Alle Dateien in allen Unterordnern werden geladen, auch in nie geöffneten Ebenen. Neue Dateien, die später im Web in diesen Ordner kommen, werden ebenfalls geladen.
- [ ] **2.5 „Speicher freigeben" an Datei und Ordner.** Auf einer geladenen Datei und auf einem Ordner ausführen.
  - Erwartet: Dateien werden wieder zur Wolke, Inhalte verschwinden vom Datenträger (Belegung sinkt). Geöffnete Dateien bleiben unverändert und werden nicht freigegeben.
- [ ] **2.6 Datei nach „Speicher freigeben" öffnen.**
  - Erwartet: Die Datei lädt normal und wird nicht sofort wieder freigegeben.
- [ ] **2.7 Freigeben innerhalb eines behaltenen Ordners (Regel).** In einem Ordner mit „Immer behalten" eine Datei freigeben.
  - Erwartet: Die Datei wird zur Wolke und bleibt es (sie wird nicht erneut geladen). Der Ordner bleibt „immer behalten", ebenso seine anderen Inhalte. Eine danach im Web in diesen Ordner gelegte Datei wird automatisch geladen. „Immer behalten" auf der freigegebenen Datei hebt die Ausnahme wieder auf.
- [ ] **2.8 Ein Pin überlebt Verschieben.** Eine behaltene Datei in einen anderen Ordner desselben Bereichs ziehen.
  - Erwartet: Sie bleibt geladen und wird nicht neu geladen.

## Löschen, Umbenennen, Verschieben

- [ ] **3.1 Datei löschen (Papierkorb).** Eine Datei im Explorer löschen.
  - Erwartet: Sie landet im Windows-Papierkorb (oder verschwindet), und nach ca. 5 Sekunden ist sie im Web im Papierkorb von Synclet.
- [ ] **3.2 Umbenennen und Verschieben im Bereich.** Datei und Ordner umbenennen und in einen anderen Ordner ziehen.
  - Erwartet: Im Web erscheint dieselbe Datei mit neuem Namen oder Ort, keine Kopie, Dateiversionen bleiben erhalten. Umlaute und Sonderzeichen bleiben richtig.
- [ ] **3.3 Windows-ungültige Namen.** Im Web eine Datei mit `:` oder abschließendem Punkt im Namen anlegen.
  - Erwartet: Im Explorer erscheint sie unter einem abgebildeten, lesbaren Namen und im Web unter dem Originalnamen. Umbenennen im Explorer zurück ändert den Namen im Web nicht grundlos.
- [ ] **3.4 Bereichsordner löschen (Papierkorb).** Den Ordner eines Bereichs (z. B. „Meine Dateien") im Explorer löschen.
  - Erwartet: Zugriff-verweigert-Dialog, nichts geht verloren.
- [ ] **3.5 Bereichsordner löschen mit Umschalt+Entf (Regel).** Auf einem Test-Bereich mit einigen Dateien.
  - Erwartet: Der Bereichsordner selbst bleibt bestehen. **Bekannt:** Explorer löscht zuerst die Inhalte von unten nach oben. In einem beschreibbaren Bereich sind die Dateien danach auch auf dem Server im Papierkorb (nach ca. 5 Sekunden), erst das Löschen des Bereichsordners wird verweigert. Notiere, was passiert, und stelle die Dateien über den Papierkorb im Web wieder her.
- [ ] **3.6 Bereichsordner umbenennen oder verschieben.**
  - Erwartet: Wird verweigert.
- [ ] **3.7 Zwei Dateien, die unter Windows gleich heißen.** Im Web `aux.txt` und `aux_.txt` in denselben Ordner legen (Windows kennt `aux` nicht als Namen, beide werden zu `aux_.txt`), danach die Datei ohne Zusatz im Web löschen.
  - Erwartet: Im Explorer trägt eine der beiden zuerst einen Zusatz in Klammern. Nach dem Löschen der anderen verschwindet der Zusatz von selbst.
- [ ] **3.8 Offline gelöscht, im Web geändert.** Netz trennen, eine Datei im Explorer löschen, sie im Web ersetzen, Netz wieder verbinden. Danach dasselbe mit einem ganzen Ordner, in dem du im Web eine Datei ersetzt.
  - Erwartet: Datei und Ordner werden im Web nicht gelöscht und erscheinen im Explorer wieder in der neuen Fassung. Das Fenster zeigt dazu ein Problem („Das Element wurde auf dem Server geändert …").

## Word, Excel und Temp-Dateien

- [ ] **4.1 Word.** `.docx` im Bereich anlegen, öffnen, ändern, speichern, schließen, dreimal wiederholen.
  - Erwartet: Im Web genau eine Datei mit drei Versionen im Verlauf. Keine `~$…`-, `~WRD…`- oder `*.tmp`-Dateien, weder im Explorer (nach Schließen) noch im Web.
- [ ] **4.2 Excel.** Dasselbe mit `.xlsx`, inklusive Speichern unter anderem Namen und zurück.
  - Erwartet: Genau eine Datei je Name, keine hexadezimal benannten Zwischendateien (z. B. `A1B2C3D4`) im Web. Die Datei behält ihre Identität (Verlauf bleibt).
- [ ] **4.3 Texteditor mit Speichermuster.** Datei in Notepad++ oder VS Code speichern (schreibt über Temp-Datei und Umbenennen).
  - Erwartet: Eine Version je Speichern, keine Zwischendatei auf dem Server.
- [ ] **4.4 Datei mit acht Hex-Zeichen (Regel).** Im Bereich eine Datei `20261130` (ohne Endung) anlegen und liegen lassen, danach dasselbe mit `notiz.txt~`.
  - Erwartet: Beide werden erst hochgeladen, wenn sie eine Minute lang unverändert sind (Programme nutzen solche Namen beim Speichern).

## Konfliktkopie

- [ ] **5.1 Zwei Seiten ändern dieselbe Datei.** Datei geladen lassen, Netz am Rechner trennen, lokal ändern und speichern. Im Web dieselbe Datei ändern. Netz wieder verbinden.
  - Erwartet: Die Webversion bleibt unter dem Originalnamen, deine lokale Fassung wird als „… (Konflikt …)" hochgeladen. Es geht nichts verloren.
- [ ] **5.2 Offene Datei bei Änderung vom Server.** Datei in Word offen halten, im Web ersetzen.
  - Erwartet: Keine Fehlermeldung beim Server-Update, spätestens nach dem Schließen der Datei erscheint die neue Fassung (Wiederholung nach 2, 4, 8, 30 und 60 Sekunden, danach jede Minute). Bleibt die Datei länger offen, erscheint im Fenster ein Problem „Änderung konnte nicht übernommen werden"; es verschwindet, sobald die neue Fassung da ist.
- [ ] **5.3 Im Web gelöscht, während die Datei in Word offen ist.** Eine geladene Datei in Word offen halten, im Web löschen, Word nach einigen Sekunden schließen.
  - Erwartet: Solange Word sie offen hat, bleibt die Datei im Explorer. Danach verschwindet sie von selbst, spätestens nach etwa einer Minute. Bleibt sie länger offen, erscheint im Fenster ein Problem „Änderung konnte nicht übernommen werden"; es verschwindet, sobald die Datei entfernt ist. Hast du sie in Word noch geändert und gespeichert, bleibt sie in jedem Fall erhalten und wird als neue Datei wieder hochgeladen.

## Mehrere Bereiche

- [ ] **6.1 Verschieben zwischen Bereichen.** Datei und Ordner aus „Meine Dateien" in den Team-Bereich ziehen und zurück.
  - Erwartet: Im Web ist sie im Zielbereich angekommen und aus dem Quellbereich verschwunden. Es ist ein Verschieben auf dem Server: dieselbe Datei mit derselben Identität, ihr Versionsverlauf bleibt erhalten, nichts wird neu hochgeladen. Inhalt stimmt.
- [ ] **6.2 Nur-Lesen-Bereich.** Den Benutzer im Team-Bereich auf „Nur lesen" setzen (Admin), dann im Explorer versuchen, dort eine Datei zu ändern, zu löschen und anzulegen.
  - Erwartet: Dateien im Bereich tragen das Nur-Lesen-Merkmal, Ändern und Löschen werden verweigert. Eine neue Datei wird nicht verweigert: sie bleibt nur lokal, wird nicht hochgeladen, und das Fenster zeigt dazu ein Problem („Der Bereich ist schreibgeschützt …"). Eine Änderung im Web erscheint trotzdem im Explorer, Inhalt lesbar.
- [ ] **6.3 Bereich verschwindet und kommt wieder.** Als Admin `anna` das Recht auf den dritten Bereich entziehen, dann zurückgeben.
  - Erwartet: Bereichsordner verschwindet im Explorer nach kurzer Zeit (auch ohne Neustart). Lokale, nicht hochgeladene Änderungen gehen dabei nicht still verloren (siehe Protokoll). Nach Rückgabe erscheint der Ordner wieder mit allem Inhalt.
- [ ] **6.4 Externer Speicher `missing`.** Einen Bereich auf externem Speicher anlegen, Speicher offline schalten (Laufwerk abziehen/Mount lösen).
  - Erwartet: Der Bereich bleibt im Explorer sichtbar, Inhalt wird nicht gelöscht, Schreiben schlägt mit einem verständlichen Hinweis fehl, nichts wird lokal gelöscht. Nach dem Wiederverbinden arbeitet er normal.

## Offline, Neustart, Abmelden

- [ ] **7.1 Offline.** Netzwerk am Rechner trennen. Geladene und behaltene Dateien öffnen, eine Datei ändern, eine neue anlegen, eine Wolken-Datei öffnen.
  - Erwartet: Geladene Dateien öffnen sich. Die Wolken-Datei lässt sich nicht öffnen, ohne dass der Explorer hängt. Änderungen bleiben lokal, das Fenster zeigt „offline". Nach Wiederverbinden werden sie hochgeladen.
- [ ] **7.2 Neustart.** Rechner neu starten und anmelden.
  - Erwartet: Synclet startet im Tray, ohne Fenster, Explorer-Eintrag ist da, alle Pins und Inhalte stimmen, nichts wird doppelt hochgeladen oder neu geladen.
- [ ] **7.3 Zweiter Start.** Synclet noch einmal starten (Startmenü), während es läuft, auch bei minimiertem oder verstecktem Fenster.
  - Erwartet: Es entsteht keine zweite Instanz, das vorhandene Fenster kommt in den Vordergrund (nicht nur das Taskleisten-Blinken).
- [ ] **7.4 Tray-Symbol.** Tray-Symbol in hellem und dunklem Windows-Design ansehen, Menü öffnen (Kontostatus, Synchronisieren, Beenden).
  - Erwartet: Symbol ist in beiden Designs gut erkennbar und scharf bei 100 % und 200 % Skalierung. Das Menü zeigt zutreffende Texte in der Systemsprache.
- [ ] **7.5 Beenden und Autostart.** „Beenden" im Tray-Menü, danach Anmeldung neu. Autostart in den Einstellungen aus- und einschalten.
  - Erwartet: Nach Beenden läuft nichts mehr, der Explorer-Ordner bleibt sichtbar, zeigt aber beim Öffnen von Wolken-Dateien einen Fehler. Autostart schreibt bzw. entfernt `HKCU\Software\Microsoft\Windows\CurrentVersion\Run\Synclet`.
- [ ] **7.6 Abmelden mit Sicherung.** Eine Datei lokal ändern, vor dem Hochladen (Netz aus) Abmelden wählen, Sicherung anlegen.
  - Erwartet: Nicht hochgeladene Dateien liegen unter `%USERPROFILE%\Synclet – Gesichert <Datum Uhrzeit>` (Windows auf Englisch: `Synclet – Saved <Datum Uhrzeit>`), der Synclet-Ordner im Explorer ist weg und das Gerät steht im Web nicht mehr unter „Sitzungen und Geräte".
- [ ] **7.7 Abmelden ohne Sicherung, mit unsynchronisierten Dateien.** Wie 7.6, aber ohne Sicherungsordner.
  - Erwartet: Der Ordner wird **nicht** gelöscht, die Dateien bleiben als normale Dateien erhalten, und die Meldung nennt den Ort und die Zahl der Dateien.
- [ ] **7.8 Abmelden ohne Besonderheiten.**
  - Erwartet: Der Ordner „Synclet – …" wird entfernt, das Token unter `%LOCALAPPDATA%\Synclet\tokens\` ist weg.
- [ ] **7.9 Gerät im Web abgemeldet.** Eine Datei lokal ändern, solange das Netz getrennt ist. Dann im Web unter „Sitzungen und Geräte" dieses Gerät abmelden und das Netz wieder verbinden.
  - Erwartet: Synclet meldet das Konto lokal ab: die nicht hochgeladene Datei liegt in einem Sicherungsordner `%USERPROFILE%\Synclet – Gesichert <Datum Uhrzeit>` (Englisch: `Synclet – Saved …`), der Synclet-Ordner und der Explorer-Eintrag sind weg, ein Hinweisfenster nennt den Sicherungsordner. Das Konto bleibt in der Liste und bietet „Erneut anmelden" an.

## Zertifikate und http

Dafür braucht es einen Testserver mit selbstsigniertem Zertifikat, das du austauschen kannst.

- [ ] **10.1 Anmelden mit selbstsigniertem Zertifikat.** Adresse eingeben, „Anmelden".
  - Erwartet: Vor dem Browser erscheint die Frage mit Adresse, Grund, Fingerabdruck und Gültigkeit; „Abbrechen" ist vorausgewählt (Eingabetaste bricht ab). Der Fingerabdruck stimmt mit `openssl x509 -noout -fingerprint -sha256 -in cert.pem` überein. Nach „Zertifikat akzeptieren" zeigt der Browser (Edge, Chrome, Firefox) seine eigene Warnung; nach dem Fortfahren klappt die Anmeldung, und Dateien laden in beide Richtungen.
- [ ] **10.2 Vertrauenswürdiges Zertifikat.** Mit einem Zertifikat von Let's Encrypt oder einer in Windows installierten eigenen CA anmelden.
  - Erwartet: Keine Frage.
- [ ] **10.3 Zertifikat wechselt.** Bei laufendem Synclet das Zertifikat des Servers austauschen, danach eine Datei lokal ändern.
  - Erwartet: Das Konto zeigt nach spätestens etwa fünf Minuten „Zertifikat des Servers prüfen" und ein Problem, die Änderung wartet, nichts geht verloren. „Zertifikat prüfen …" zeigt den alten und den neuen Fingerabdruck. Abbrechen ändert nichts; nach dem Akzeptieren wird die Änderung hochgeladen, ohne neue Anmeldung.
- [ ] **10.4 http.** `http://<IP des Servers>` eingeben.
  - Erwartet: „Nur https://-Adressen sind erlaubt …", es öffnet sich kein Browser.
- [ ] **10.5 Bestehendes Konto mit http.** Mit einer älteren Beta über `http://<private IP>` angemeldet sein, dann aktualisieren.
  - Erwartet: Das Konto synchronisiert weiter und zeigt dauerhaft „Verbindung nicht verschlüsselt …". Nach „Erneut anmelden" mit der https-Adresse bleibt der Ordner im Explorer derselbe (auch sein Name), nichts wird neu geladen, und der Hinweis ist weg.

## Deinstallieren und Aktualisieren

- [ ] **9.1 Aktualisieren, während Synclet läuft.** Synclet läuft, das Setup einer neueren (oder derselben) Version ausführen.
  - Erwartet: Synclet wird vor dem Ersetzen der Dateien beendet und nach der Installation wieder gestartet (still: im Tray). Pins und Inhalte bleiben, nichts wird neu geladen.
- [ ] **9.2 Deinstallieren, während Synclet läuft.** Bei laufendem Synclet über „Apps" deinstallieren.
  - Erwartet: Synclet wird beendet, dann folgen die Fragen. Beendet es sich nicht (z. B. hängt), bricht die Deinstallation mit der Meldung „Synclet läuft noch und hat sich nicht beendet …" ab und ändert nichts.
- [ ] **9.3 Ordner abmelden: Ja.** Vorher: einige Wolken-Dateien, einige geladene Dateien. Bei der ersten Frage auf die Zahlen achten, dann „Ja".
  - Erwartet: Die Frage nennt die Zahl der nur online vorhandenen Dateien (werden entfernt) und der lokal vorhandenen (bleiben); die Zahlen stimmen ungefähr mit dem Ordner überein. Danach: Wolken-Dateien sind weg (sie bleiben auf dem Server), geladene Dateien bleiben als normale Dateien im Ordner, der Explorer-Eintrag „Synclet – …" ist verschwunden.
- [ ] **9.4 Ordner abmelden: Nein.** Neu installieren, anmelden, erneut deinstallieren, bei der ersten Frage „Nein".
  - Erwartet: Die Ordner bleiben bei Windows registriert (Explorer-Eintrag bleibt, Wolken-Dateien lassen sich ohne Synclet nicht öffnen). Die zweite Frage (Anmeldung und Zustand entfernen) kommt nicht: ohne Abmelden der Ordner bleiben Anmeldung und Zustand erhalten. Nach einer Neuinstallation übernimmt Synclet die Ordner wieder.
- [ ] **9.5 Anmeldung und Zustand entfernen.** Deinstallieren, erste Frage „Ja", zweite Frage (Anmeldung und Zustand) „Ja".
  - Erwartet: `%LOCALAPPDATA%\Synclet\` ist weg (Token, Zustand, Protokolle). Nach einer Neuinstallation muss man sich neu anmelden. Mit „Nein" bei der zweiten Frage bleibt der Ordner `%LOCALAPPDATA%\Synclet\` erhalten.

## Wegwerf-Test

Zeigt, dass der Client nichts Unerwartetes auf den Server schreibt.

- [ ] **8.1 Frischer Server-Ordner.** Auf einem Testserver einen eigenen Bereich leer anlegen, Client anmelden, im Explorer: Ordner anlegen, Dateien einfügen, umbenennen, verschieben, löschen, eine Word- und Excel-Datei mehrfach speichern, einen Texteditor benutzen, Pins setzen und aufheben, einmal offline gehen und neu verbinden.
- [ ] **8.2 Vergleich.** Den Inhalt des Server-Ordners (Web-Download oder Blick in `SYNCLET_DATA`) mit dem Explorer-Ordner vergleichen, z. B. mit `diff -r`.
  - Erwartet: Dieselben Dateien mit demselben Inhalt, und **nur** die Dateien, die du angelegt hast. Keine `desktop.ini`, `Thumbs.db`, `~$…`-Dateien, `*.tmp`, keine Zwischendateien aus Office und keine Dateien, die der Client selbst angelegt hat.

## Protokolle und Zustand

- Protokolle: `%LOCALAPPDATA%\Synclet\logs\synclet-JJJJMMTT.log`, 14 Tage.
- Zustand und Konten: `%LOCALAPPDATA%\Synclet\`, Tokens (DPAPI, nur dieser Benutzer) unter `...\tokens\<Key16>.bin`.
- Bei Problemen die jüngste Protokolldatei und die Windows-Ereignisanzeige (Anwendung) beilegen.
