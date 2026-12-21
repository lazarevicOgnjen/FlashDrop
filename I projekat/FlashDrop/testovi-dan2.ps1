# testovi za dan 2, pokrece se iz foldera FlashDrop dok docker compose radi
$api = "http://127.0.0.1:8080/api"
$script:proslo = 0
$script:palo = 0
$script:testAkcije = @()

# ---------- pomocne funkcije ----------

# uporedi ocekivano i dobijeno, pa ispise da li je test prosao
function Proveri($opis, $ocekivano, $dobijeno) {
    if ("$ocekivano" -eq "$dobijeno") {
        Write-Host "PROSLO  $opis" -ForegroundColor Green
        $script:proslo++
    }
    else {
        Write-Host "PALO    $opis (ocekivano: $ocekivano, dobijeno: $dobijeno)" -ForegroundColor Red
        $script:palo++
    }
}

# salje zahtev i vraca status i podatke, i kad server vrati gresku
function Pozovi($metoda, $putanja, $telo) {
    $podesavanja = @{
        Uri             = "$api$putanja"
        Method          = $metoda
        UseBasicParsing = $true
    }
    if ($null -ne $telo) {
        $podesavanja.Body = $telo | ConvertTo-Json
        $podesavanja.ContentType = "application/json"
    }

    $status = 0
    $podaci = $null
    try {
        $odgovor = Invoke-WebRequest @podesavanja
        $status = [int]$odgovor.StatusCode
        if ($status -ne 204) {
            $podaci = $odgovor.Content | ConvertFrom-Json
        }
    }
    catch {
        # powershell za 400, 404 i 409 baca gresku, a nama treba samo broj
        if ($null -ne $_.Exception.Response) {
            $status = [int]$_.Exception.Response.StatusCode
        }
    }
    return [pscustomobject]@{ Status = $status; Podaci = $podaci }
}

# komanda pravo u redis, npr. Redis GET app:seeded
function Redis {
    docker compose exec -T redis redis-cli @args
}

# pravi test akciju i pamti njen id, da je na kraju obrisemo
function NapraviAkciju {
    $telo = @{
        naziv = "Test akcija"; opis = "Za testove"; staraCena = 1000; akcijskaCena = 500
        pocetnaKolicina = 5; radnjaAdresa = "Test adresa 1"; trajanjeMin = 60
    }
    $odgovor = Pozovi "POST" "/sales" $telo
    if ($odgovor.Status -ne 201) {
        throw "Test akcija nije napravljena, status je $($odgovor.Status)."
    }
    $script:testAkcije += $odgovor.Podaci.id
    return $odgovor.Podaci.id
}

# rucno upisuje rezervaciju, jer rezervisanje stize tek treceg dana
function DodajRezervaciju($idAkcije, $idRezervacije, $status) {
    Redis HSET "order:$idRezervacije" sale_id $idAkcije kupac_ime marko vaucer_kod TEST izabrani_rok_min 60 status $status | Out-Null
    Redis SADD "sale:${idAkcije}:orders" $idRezervacije | Out-Null
    if ($status -eq "CEKA_PREUZIMANJE") {
        Redis SET "pickup:${idRezervacije}:timer" 1 EX 3600 | Out-Null
    }
}

# ---------- testovi ----------

function TestUloge {
    Write-Host "`n1. Demo uloge"
    $marko = Pozovi "POST" "/login" @{ username = "marko" }
    $petar = Pozovi "POST" "/login" @{ username = "petar" }
    $ana = Pozovi "POST" "/login" @{ username = " Ana " }
    $nepoznat = Pozovi "POST" "/login" @{ username = "nepostojeci" }
    $zvezdica = Pozovi "POST" "/login" @{ username = "*" }

    Proveri "marko je kupac" "kupac" $marko.Podaci.role
    Proveri "petar je kupac" "kupac" $petar.Podaci.role
    Proveri "ana je prodavac, i kad se unese ' Ana '" "prodavac" $ana.Podaci.role
    Proveri "nepoznat korisnik dobija 404" 404 $nepoznat.Status
    Proveri "zvezdica kao ime dobija 400" 400 $zvezdica.Status
}

function TestCrud {
    Write-Host "`n2. Pravljenje, citanje, produzenje i brisanje"
    $id = NapraviAkciju
    $procitana = Pozovi "GET" "/sales/$id"
    Proveri "napravljena akcija moze da se procita" "Test akcija" $procitana.Podaci.naziv
    Proveri "nova akcija je aktivna" "AKTIVNO" $procitana.Podaci.status

    $lista = Pozovi "GET" "/sales"
    Proveri "akcija je na listi aktivnih" $true ($lista.Podaci.id -contains $id)

    $produzena = Pozovi "PATCH" "/sales/$id/extend" @{ minuti = 30 }
    $dodatoSekundi = $produzena.Podaci.ttlSeconds - $procitana.Podaci.ttlSeconds
    Proveri "produzenje vraca 200" 200 $produzena.Status
    # par sekundi tolerancije, jer vreme tece i dok test radi
    Proveri "dodato je oko 30 minuta" $true (($dodatoSekundi -gt 1770) -and ($dodatoSekundi -le 1800))

    $losa = Pozovi "POST" "/sales" @{ naziv = ""; staraCena = 100; akcijskaCena = 50 }
    Proveri "akcija bez naziva dobija 400" 400 $losa.Status

    $brisanje = Pozovi "DELETE" "/sales/$id"
    $posleBrisanja = Pozovi "GET" "/sales/$id"
    $ponovoBrisanje = Pozovi "DELETE" "/sales/$id"
    Proveri "brisanje vraca 204" 204 $brisanje.Status
    Proveri "obrisana akcija vise ne postoji" 404 $posleBrisanja.Status
    Proveri "drugo brisanje iste akcije dobija 404" 404 $ponovoBrisanje.Status
}

function TestParalelnaProduzenja {
    Write-Host "`n3. Dva paralelna produzenja, 10 puta zaredom"
    $id = NapraviAkciju
    $rokPre = [long](Redis HGET "sale:$id" expires_at)

    Add-Type -AssemblyName System.Net.Http
    $klijent = New-Object System.Net.Http.HttpClient
    $uspesnih = 0

    for ($krug = 1; $krug -le 10; $krug++) {
        # saljemo oba zahteva odmah, ne cekamo da se prvi zavrsi
        $slanja = @()
        for ($broj = 1; $broj -le 2; $broj++) {
            $metoda = New-Object System.Net.Http.HttpMethod "PATCH"
            $zahtev = New-Object System.Net.Http.HttpRequestMessage $metoda, "$api/sales/$id/extend"
            $zahtev.Content = New-Object System.Net.Http.StringContent '{"minuti":5}', ([System.Text.Encoding]::UTF8), "application/json"
            $slanja += $klijent.SendAsync($zahtev)
        }

        # tek sad cekamo oba odgovora
        foreach ($slanje in $slanja) {
            if ([int]$slanje.Result.StatusCode -eq 200) {
                $uspesnih++
            }
        }
    }
    $klijent.Dispose()

    $rokPosle = [long](Redis HGET "sale:$id" expires_at)
    $rokTajmera = [long](Redis PEXPIRETIME "sale:${id}:timer")
    $dodatoMinuta = ($rokPosle - $rokPre) / 60000

    Proveri "svih 20 produzenja je uspelo" 20 $uspesnih
    Proveri "nijedno se nije izgubilo, dodato je 20 x 5 minuta" 100 $dodatoMinuta
    Proveri "tajmer ima isti rok kao akcija" $rokPosle $rokTajmera
}

function TestStatistika {
    Write-Host "`n4. Statistika, jedan preuzet i jedan istekao vaucer"
    $pre = (Pozovi "GET" "/stats").Podaci
    $id = NapraviAkciju
    DodajRezervaciju $id "$id-preuzet" "PREUZETO"
    DodajRezervaciju $id "$id-istekao" "ISTEKLO"
    $posle = (Pozovi "GET" "/stats").Podaci

    # ako u bazi nema drugih zavrsenih vaucera, ovo je tacno 50
    $preuzeto = $pre.preuzetoVaucera + 1
    $zavrseno = $pre.preuzetoVaucera + $pre.istekloVaucera + 2
    $ocekivano = [math]::Round([decimal](100 * $preuzeto) / $zavrseno, 2, [MidpointRounding]::AwayFromZero)

    Proveri "broj preuzetih je veci za 1" $preuzeto $posle.preuzetoVaucera
    Proveri "broj isteklih je veci za 1" ($pre.istekloVaucera + 1) $posle.istekloVaucera
    Proveri "realizacija je $ocekivano%" $true ([decimal]$posle.procenatRealizacije -eq $ocekivano)
}

function TestIstekIBrisanje {
    Write-Host "`n5. Istek akcije i nastavak prekinutog brisanja (najvise 40 sekundi)"
    $istekla = NapraviAkciju
    DodajRezervaciju $istekla "$istekla-vaucer" "CEKA_PREUZIMANJE"
    # skratimo tajmer na 2 sekunde, da ne cekamo sat vremena
    Redis EXPIRE "sale:${istekla}:timer" 2 | Out-Null

    # glumimo da je server pao usred brisanja: oznaka je tu, a podaci su ostali
    $prekinuta = NapraviAkciju
    DodajRezervaciju $prekinuta "$prekinuta-vaucer" "CEKA_PREUZIMANJE"
    Redis HSET "sale:$prekinuta" status BRISANJE | Out-Null
    Redis SREM sales:active $prekinuta | Out-Null
    Redis DEL "sale:${prekinuta}:timer" | Out-Null

    # worker proverava na 30 sekundi, pa gledamo svake sekunde da li je zavrsio
    for ($sekunda = 1; $sekunda -le 40; $sekunda++) {
        Start-Sleep -Seconds 1
        $statusIstekle = (Pozovi "GET" "/sales/$istekla").Podaci.status
        $statusPrekinute = (Pozovi "GET" "/sales/$prekinuta").Status
        if (($statusIstekle -eq "ZAVRSENO") -and ($statusPrekinute -eq 404)) {
            break
        }
    }

    Proveri "istekla akcija je zavrsena" "ZAVRSENO" $statusIstekle
    Proveri "istekla akcija nije na listi aktivnih" 0 (Redis SISMEMBER sales:active $istekla)
    Proveri "vaucer istekle akcije i dalje vazi" "CEKA_PREUZIMANJE" (Redis HGET "order:$istekla-vaucer" status)
    $produzenje = Pozovi "PATCH" "/sales/$istekla/extend" @{ minuti = 30 }
    Proveri "istekla akcija ne moze da se produzi, 409" 409 $produzenje.Status

    Proveri "prekinuto brisanje je zavrseno" 404 $statusPrekinute
    $ostaci = Redis EXISTS "sale:${prekinuta}:orders" "order:$prekinuta-vaucer" "pickup:$prekinuta-vaucer:timer"
    Proveri "nije ostala nijedna rezervacija ni tajmer" 0 $ostaci
}

# ---------- pokretanje ----------

$provera = Pozovi "GET" "/stats"
if ($provera.Status -ne 200) {
    Write-Host "Aplikacija ne radi. Prvo pokreni: docker compose up --build -d" -ForegroundColor Red
    exit 1
}

try {
    TestUloge
    TestCrud
    TestParalelnaProduzenja
    TestStatistika
    TestIstekIBrisanje
}
finally {
    # pocistimo za sobom, i kad nesto pukne
    foreach ($id in $script:testAkcije) {
        Pozovi "DELETE" "/sales/$id" | Out-Null
    }
}

Write-Host "`nProslo: $($script:proslo), palo: $($script:palo)"
if ($script:palo -gt 0) {
    exit 1
}
