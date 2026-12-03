# BlueMenu

Menu Bluetooth rápido, discreto e em segundo plano para **Windows 10**, desenvolvido em **WPF (.NET 9)** para substituir o fluxo lento das Configurações nativas do sistema.

> No Windows 10, o atalho da Central de Ações apenas liga ou desliga o rádio Bluetooth — obrigando o usuário a abrir as Configurações toda vez que precisa conectar ou desconectar um fone. O **BlueMenu** resolve isso com um flyout nativo na bandeja do sistema, conexão em 1 clique e reconexão automática com prioridade por favoritos.

---

## Principais Recursos

- **Flyout estilo Fluent Dark na bandeja:** visual limpo inspirado nos utilitários nativos do Windows (`Quick Settings`, `EarTrumpet`, `Twinkle Tray`), sem poluição visual.
- **Conexão e desconexão em 1 clique:** ativa e desativa perfis de áudio Classic (`A2DP AudioSink`, `Handsfree`, `AVRCP`) e dispositivos BLE diretamente pelo menu.
- **Lista de Favoritos (`★`) com prioridade:** marque seus dispositivos principais com a estrela. Quando múltiplos dispositivos estiverem visíveis, o **BlueMenu** conecta automaticamente o favorito antes de qualquer outro (com janela de prioridade de 2s e cooldown de 60s após desconexão manual).
- **Auto-conectar áudio em segundo plano:** watcher BLE passivo detecta fones ao sair do estojo (incluindo anúncios Google/JBL Fast Pair `0xFE2C`) e reconecta automaticamente.
- **Atualização em tempo real:** `DeviceWatcher` monitora `System.Devices.Aep.IsConnected` para refletir conexões e desconexões instantaneamente enquanto a janela está aberta.
- **Leitura de bateria:** exibe percentual nativo do Windows (PnP) e bateria individual Fast Pair (`E`, `D`, `Estojo`) quando disponível.
- **Varredura e pareamento integrados:** botão **Procurar** para descobrir e parear novos dispositivos sem abrir as Configurações do Windows.
- **Atalho global e inicialização:** abra ou feche de qualquer lugar com `Ctrl + Alt + B` e ative **Iniciar com o Windows** pelo menu de contexto da bandeja.

---

## Download e Uso Rápido

1. Baixe o executável `BlueMenu.exe` na página de [**Releases**](https://github.com/caiquebmaso/BlueMenu/releases).
2. Execute o `BlueMenu.exe` (não precisa instalar nada — versão standalone `win-x64`).
3. Use pelo ícone na bandeja do sistema ou pressione **`Ctrl + Alt + B`**.

### Atalhos e Controles
| Ação | Como fazer |
| :--- | :--- |
| Abrir / Ocultar menu | Clique esquerdo no ícone da bandeja ou `Ctrl + Alt + B` |
| Minimizar para a bandeja | Botão **✕**, tecla `Esc` ou clicar fora da janela |
| Priorizar dispositivo | Clique na estrela **★** ao lado do dispositivo |
| Opções avançadas | Clique direito no ícone da bandeja (*Auto-conectar*, *Iniciar com o Windows*, *Sair*) |

---

## Arquitetura

- **`BluetoothService.cs`** — Motor híbrido Win32 (`bthprops.cpl` / `BluetoothSetServiceState`) + WinRT (`Windows.Devices.Bluetooth`, `BluetoothLEAdvertisementWatcher`, `DeviceWatcher`, `Radio`).
- **`MainWindow.xaml(.cs)`** — Interface flyout WPF com posicionamento automático acima da barra de tarefas, animação de entrada e atualização sem flickering por assinatura de estado.
- **`TrayIconHelper.cs`** — Ícone dinâmico na bandeja com indicador de rádio desligado, pronto ou conectado.
- **`AppSettings.cs`** — Persistência local em `%LOCALAPPDATA%\BlueMenu\settings.json` e registro de inicialização no Windows (`HKCU\...\Run`).

---

## Como Compilar do Código-Fonte

Pré-requisitos: **Windows 10 (19041+)** e **.NET 9 SDK** (ou superior).

```powershell
# Build padrão
dotnet build BlueMenu.csproj -c Release

# Gerar executável único standalone (win-x64)
dotnet publish BlueMenu.csproj -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true
```
