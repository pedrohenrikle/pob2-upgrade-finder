# PoB2 Upgrade Finder (Web App Local)

Aplicação web local (`.NET 10` + ASP.NET Core + UI HTML/CSS/JS) que reutiliza a engine real do **Path of Building 2** instalado no PC (`lua51.dll`) para:
- Carregar sua build automaticamente do PoB2 local (builds salvas `.xml`), ou via upload/colagem de XML — **sem precisar fazer login no app** (a sincronização da conta fica por conta do próprio PoB2);
- Consultar o mercado oficial do PoE2 (`api/trade2`) com cache local e controle de rate limit;
- Calcular **% DPS, % EHP, % Life (+flat) e +Resistências** exatos de cada item;
- Otimizar o melhor **combo multi-slot dentro do orçamento total** (ex.: `7 ex`), validando requisitos cruzados de `Str/Dex/Int`;
- Verificar se cada anúncio ainda está à venda e abrir o **link direto** para o item no Trade.

## Como rodar localmente

```powershell
cd C:\Users\pedro\.gemini\antigravity\scratch\pob2-upgrade-finder
dotnet run
```

O app abre automaticamente em `http://127.0.0.1:5080`.

## Como mandar para um amigo (executável portátil)

Gere uma pasta pronta para Windows x64 (ele **não** precisa ter o .NET SDK instalado — só o **Path of Building Community (PoE2)** instalado no PC dele):

```powershell
dotnet publish -c Release -r win-x64 --self-contained true -o .\dist\PoB2UpgradeFinder
```

Compacte a pasta `.\dist\PoB2UpgradeFinder` em `.zip` e envie. Ao abrir `PoB2UpgradeFinder.exe`, o app detecta automaticamente a instalação do PoB2 do computador dele e abre o navegador.

## Estrutura de dados do usuário

Tudo fica isolado em `%LOCALAPPDATA%\PoB2UpgradeFinder\` (`config.json`, `cache\`, `tmp\`). **Nenhum arquivo dentro da pasta do PoB2 é modificado.**
