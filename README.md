# FlashDrop

FlashDrop je veb aplikacija za kratke rasprodaje. Prodavac objavi akciju sa ograničenim trajanjem i brojem komada. Kupac rezerviše artikal, dobije vaučer i ima izabrani rok da ga preuzme u radnji. Ako ne dođe na vreme, vaučer ističe, a komad se vraća u prodaju ako akcija još traje.

Redis je jedina baza u projektu. Backend je napisan u .NET 10 (ASP.NET Core i StackExchange.Redis), a frontend u običnom HTML-u i JavaScript-u.

## Pokretanje

Potreban je samo Docker (Docker Desktop na Windows-u). Portovi 8080, 6379 i 8001 treba da budu slobodni.

```bash
git clone https://github.com/lazarevicOgnjen/NBP.git
cd NBP
docker compose up --build
```

| Adresa | Šta je tu |
|---|---|
| http://127.0.0.1:8080 | Aplikacija |
| http://127.0.0.1:8080/health | Provera da li backend vidi Redis |
| http://127.0.0.1:8001 | RedisInsight, pregled podataka u bazi |

Da li sve radi može da se proveri na ruti `GET /health`. Ako je u redu, vraća status 200 i `{"status":"ok","redis":"connected"}`, a ako Redis nije dostupan, vraća 503.

Aplikacija se zaustavlja komandom `docker compose down`. Podaci ostaju sačuvani za sledeće pokretanje.

### Korisnici za prijavu

Prijava je samo po korisničkom imenu, bez lozinke. Korisnici i pet početnih akcija upisuju se sami pri prvom pokretanju.

| Korisničko ime | Uloga | Početne akcije |
|---|---|---|
| `ana` | Prodavac | Patike, Slušalice, Ranac |
| `jovan` | Prodavac | Sat, Lampa |
| `marko` | Kupac | |
| `petar` | Kupac | |
