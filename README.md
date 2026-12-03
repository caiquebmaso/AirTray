# BlueMenu

Menu Bluetooth rápido e moderno em segundo plano para **Windows 10** (WPF / .NET 9), feito para substituir o fluxo lento das Configurações nativas.

## Recursos
- **Flyout na bandeja do sistema** com visual Fluent Dark e atalho global `Ctrl + Alt + B`.
- **Conectar / Desconectar em 1 clique** para dispositivos pareados (áudio Classic e BLE).
- **Lista de Favoritos (`★`)** com prioridade absoluta na reconexão automática.
- **Auto-conectar áudio** via watcher BLE/Fast Pair (`0xFE2C`) e atualização em tempo real (`DeviceWatcher`).
- **Leitura de bateria** (Windows PnP + Fast Pair L/R/Estojo).
- **Procurar por perto** para parear novos dispositivos direto pelo menu.

## Como compilar
```powershell
dotnet build BlueMenu.csproj -c Release
```
O executável será gerado em `bin\Release\net9.0-windows10.0.19041.0\BlueMenu.exe`.
