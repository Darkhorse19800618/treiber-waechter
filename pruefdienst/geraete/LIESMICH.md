# Gerätekennungen weiterer PCs

Der Testlauf (`Testlauf.cmd`) legt auf dem Desktop die Datei `Treiber-Waechter-Geraetekennungen.txt` ab.
Sie enthält nur Geräteklasse, Treiberversion und Hardware-IDs, keine Namen oder Seriennummern.

Jede Datei hier (`pc-01.txt`, `pc-02.txt`, …) wird vom Prüfdienst gelesen. Er sucht dann im Microsoft
Update Catalog gezielt nach Treibern für genau diese Geräte, zusätzlich zu `../suchbegriffe.json`.
