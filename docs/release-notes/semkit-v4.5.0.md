Primeira versão da edição **sem o kit de vBIOS**. Ela usa só interfaces públicas e instala ao lado da edição com o kit, com pasta, dados e atualizações próprios. Para trazer seus perfis, exporte um backup na outra edição e importe aqui (aba Perfis).

> **Versão de teste.** Passa nos 142 testes automáticos com uma placa simulada. Ainda não foram testados numa placa real: a potência em watts, a medição de potência, o limite do clock do núcleo, a pausa por temperatura, o instalador e a atualização automática. Comece com valores moderados.

## Novidades

- **Potência da GPU em watts** (OEM, notebooks Tongfang/Uniwill). Escolha de quanto a placa pode puxar, da base até o teto que ela informa. O app configura o TGP configurável e o Dynamic Boost para isso. Pode ser salvo em perfil e aplicado ao iniciar.
- **Medir potência real** (OEM). Põe a GPU em carga por 15 segundos e compara a média com o valor gravado no firmware. Se não chegar, mostra o motivo: limite de energia, temperatura, corte do notebook limite de clock ou carga leve demais. Para sozinho a 90 °C, ou no limite da sua proteção por temperatura se ele for menor.
- **Gravação segura no firmware.** O app só grava os quatro registradores que conhece, na ordem certa, confere cada valor e devolve os anteriores se algo falhar. Placas ainda não testadas ficam bloqueadas até você aceitar o risco.
- **Atualização automática.** Em Opções → Atualizações, o app procura versões novas no GitHub (1 minuto depois de abrir e a cada 12 horas), avisa e instala com um clique. O instalador é conferido pelo tamanho e pelo SHA-256 publicado pelo GitHub. Se você quiser, ele instala sozinho.
- **Limitar clock do núcleo** (Ajustes). Trava o clock máximo do núcleo pela NVML pública, como o `nvidia-smi -lgc`. Junto com um offset positivo vira um undervolt: o mesmo clock com menos tensão, menos calor e menos consumo. Pode ser salvo em perfil.
- **Proteção por temperatura** (Ajustes). Escolha a temperatura de pausa (50–95 °C). Depois de 3 leituras seguidas nessa temperatura, o app zera os offsets positivos e destrava a VRAM. Quando a GPU passa 1 minuto 10 °C abaixo do limite, os ajustes voltam (opcional).
- **Iniciar com o Windows** (Opções). Pode abrir na bandeja e aplicar um perfil automaticamente.
- **Barra de estado.** Mostra se a GPU confere com o perfil ativo, com os botões Aplicar e Zerar.

## Correções

- Fechar pelo Alt+F4 ou pela barra de tarefas não deixa mais o app preso em segundo plano.
- A interface não congela mais quando o driver reinicia ou a GPU some.
- O perfil volta a ser reaplicado depois de um reinício do driver.
- Drivers anteriores ao 555 não derrubam mais o monitor (offsets aparecem como indisponíveis).
- O gráfico não é redesenhado com a janela escondida (menos CPU na bandeja).

## Requisitos

Windows 10 ou 11 de 64 bits, GPU NVIDIA com driver recente e permissão de administrador.

---

First release of the edition **without the vBIOS kit**. It uses public interfaces only and installs next to the edition with the kit, with its own folder, data and updates. To bring your profiles, export a backup in the other edition and import it here (Profiles tab).

> **Test release.** It passes all 142 automated tests against a simulated card. Not yet tested on a real card: power in watts, power measurement, core clock limit, temperature pause, the installer and automatic updates. Start with moderate values.

## What's new

- **GPU power in watts** (OEM, Tongfang/Uniwill laptops). Choose how much the card may draw, from its base to the ceiling it reports. The app sets configurable TGP and Dynamic Boost to match. It can be saved in a profile and applied at startup.
- **Measure real power** (OEM). Loads the GPU for 15 seconds and compares the average with the value set in the firmware. If it falls short, it shows why: power limit, temperature, a cut by the laptop, a clock limit, or a load that is too light. It stops by itself at 90 °C, or at your temperature protection limit if that is lower.
- **Safe firmware writes.** The app writes only the four registers it knows, in the right order, checks every value and puts the previous ones back if something fails. Boards that have not been tested stay locked until you accept the risk.
- **Automatic updates.** In Options → Updates, the app checks GitHub for new versions (1 minute after start and every 12 hours), notifies you and installs them in one click. The installer is verified by size and by the SHA-256 that GitHub publishes. It can also install updates on its own.
- **Limit core clock** (Tuning). Caps the maximum core clock through public NVML, like `nvidia-smi -lgc`. Combined with a positive offset this is an undervolt: the same clock at lower voltage, with less heat and lower power. It can be saved in a profile.
- **Temperature protection** (Tuning). Choose a pause temperature (50–95 °C). After 3 readings in a row at that temperature, positive offsets go to 0 and the VRAM is unlocked. Once the GPU has spent 1 minute 10 °C below the limit, the tuning returns (optional).
- **Start with Windows** (Options). It can start in the tray and apply a profile automatically.
- **Status bar.** Shows whether the GPU matches the active profile, with Apply and Reset buttons.
