# PS4 Ilicio Trophy

Aplicação desktop para Windows construída em **.NET 8 + WinForms + Microsoft Edge WebView2** para gerenciar, editar, reassinar (*resign*), sincronizar via **PSNProfiles** e enviar arquivos de troféus (`NPWR` / `TRP` / `TROPHY.CONF` / `TROPTRNS.DAT` / `TROPTITL.DAT`) diretamente para o **PlayStation 4** via **PS4DBG** e **FTP**.

![Interface principal do PS4 Ilicio Trophy](imagens/tela.png)

> ⚠️ **Aviso importante:** Este projeto destina-se ao gerenciamento, backup, restauração e edição de arquivos de troféus em consoles **PS4** com ambiente de desenvolvimento/homebrew habilitado (`GoldHEN` / `ps4debug`). Mantenha sempre backups locais dos seus diretórios de troféus antes de gravar ou limpar dados no console.

---

## Principais Recursos

- **Fluxo guiado e operação completa com o console (`Console PS4`):**
  - Conexão direta ao PS4 configurando IP, **Porta PS4DBG** (`744`), **Porta FTP** (`1337` / `2121`) e **Porta BinLoader** (`9020`).
  - Envio integrado do payload `ps4debug.bin`, gerenciamento de múltiplos servidores salvos e seleção dos perfis de usuário do console.
  - Visualização das pastas `NPWR` com tags de status (**MONTADO / DESMONTADO**, **No Portfólio / Fora**), montagem/desmontagem e atalhos de **Limpeza PS4** (`db` & `sce_trop`).
- **Editor de Troféus avançado (`Editor de Troféus`):**
  - Leitura e gravação binária de `TROPHY.CONF`, `TROPTRNS.DAT` e `TROPTITL.DAT` com suporte a arquivos `.TRP` (`TrpArchiveReader`) e timestamps Sony (`SonyTimeCodec`).
  - **Custom Timestamps** baseado em **Perfil Legítimo** do banco do PSNProfiles: exibe contagem de troféus e **tempo de platina (em dias)**, permite ajustar proporcionalmente pela data/hora do último troféu ou capturar diretamente uma URL do **PSNProfiles** (incluindo grupos base e **DLCs**).
  - Envio para o PS4 com opções dedicadas (**Somente Enviar** e **Enviar e Desmontar**) e atalho integrado para **Limpeza PS4** (`db` & `sce_trop`).
- **Portfólio Local (`Portfólio Local`):**
  - Catalogação em banco **SQLite** local (`AppDbContext` em modo `WAL`), listagem alfabética paginada (`10` jogos por página), seleção individual ou de todos os jogos, filtro por jogos com **DLCs**, visualização de troféus e tags coloridas diferenciando `conf + data` e `perfil PSN`.
- **Integração PSNProfiles (`PSNProfiles`):**
  - Captura de listas e horários reais de conquista via `AngleSharp` e navegador embutido interativo (`PsnBrowserDialog`) quando necessário.
  - Armazenamento local em ordem alfabética (`10` jogos por página) exibindo **dias até a platina** e quantidade de **DLCs**.
- **Explorador FTP & Configurações (`Explorador FTP` / `Configurações`):**
  - Navegação e manipulação direta de diretórios do PS4 via `FluentFTP`.
  - Cadastro de **Perfis de User ID para Resign** com suporte a **avatar personalizado** enviado da própria máquina e exibido na barra lateral.
- **Interface Dark Pro & Instalador Windows 11:**
  - Design **Dark Pro** (`#1e1e1e`, destaque `#0a84ff` e acento holográfico) com barra de título escura nativa (`DwmSetWindowAttribute`), janela **Logs**, janela **Sobre** e instalador oficial **Inno Setup 6** self-contained (`PS4IlicioTrophy-Setup-1.0.0.exe`).

---

## Arquitetura do Repositório

```text
PS4Trophy.sln
├── src/
│   ├── PS4Trophy.Core/               # Parser binário (TRP/DAT/CONF), SonyTimeCodec, PS4DBG, FTP e serviços
│   ├── PS4Trophy.Data/               # Contexto SQLite (WAL), portfólio, perfis PSNProfiles, configs e MasterDB
│   ├── PS4Trophy.Web/                # Cliente e parser AngleSharp para páginas do PSNProfiles
│   └── PS4Trophy.App/                # Host WinForms + WebView2, ponte C#/JS (WebBridge) e UI (wwwroot/)
├── tests/
│   └── PS4Trophy.Core.Tests/         # Suíte de testes automatizados xUnit (29 testes)
├── tools/
│   └── unlocker.exe                  # Utilitário auxiliar empacotado junto à aplicação
├── installer/
│   ├── PS4IlicioTrophy.iss           # Script Inno Setup (instalador Windows self-contained)
│   ├── build-installer.ps1           # Script PowerShell de publicação Release + compilação do instalador
│   └── assets/                       # Banners e imagens multi-DPI (100% / 150% / 200%) do instalador
├── imagens/                          # Ícone, capturas e assets visuais do projeto
└── Directory.Build.props             # Configuração compartilhada (.NET / PlatformTarget x86)
```

---

## Pré-requisitos

### Para uso no Windows
- **Windows 10** (`19041+`) ou **Windows 11**;
- **Microsoft Edge WebView2 Runtime** (nativo no Windows 11);
- Utilize o instalador pronto **`PS4IlicioTrophy-Setup-1.0.0.exe`** disponível na seção **Releases** do repositório (já inclui o runtime **.NET 8 self-contained**).

### Para compilação a partir do código-fonte
- [.NET 8.0 SDK (Windows)](https://dotnet.microsoft.com/download/dotnet/8.0) com alvo `x86` (`PlatformTarget=x86`);
- Repositório irmão **`PS4-Mount`** presente em `..\PS4-Mount\` (referenciado por `PS4Trophy.sln`, contendo `PS4TrophyMount.Core.csproj` e `aMounterOfTrophies.exe`);
- [Inno Setup 6](https://jrsoftware.org/isinfo.php) *(opcional, para gerar o instalador `.exe`)*;
- Node.js *(opcional, para validar sintaxe dos módulos JavaScript com `node --check`)*.

---

## Como Compilar, Testar e Empacotar

### 1. Restaurar e compilar em Release (`x86`)
```powershell
dotnet build PS4Trophy.sln -c Release -p:Platform=x86
```

### 2. Executar os testes automatizados
```powershell
dotnet test tests\PS4Trophy.Core.Tests\PS4Trophy.Core.Tests.csproj -p:Platform=x86
```

### 3. Gerar o instalador para Windows (`PS4IlicioTrophy-Setup-1.0.0.exe`)
```powershell
powershell -ExecutionPolicy Bypass -File .\installer\build-installer.ps1
```
O executável final será gerado em `artifacts\installer\PS4IlicioTrophy-Setup-1.0.0.exe`.

---

## Créditos

- **[@Ilicio](https://github.com/Ilicio)** ([YouTube @iliciojr](https://www.youtube.com/@iliciojr)) — idealização, desenvolvimento, interface e empacotamento do **PS4 Ilicio Trophy**.
- **Gemini** e **Claude** via **Antigravity** — assistência na engenharia, UI, testes, documentação e empacotamento.
