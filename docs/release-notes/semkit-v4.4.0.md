Primeira versão da edição **sem o kit de vBIOS**. Ela usa só interfaces públicas e instala ao lado da edição com o kit, com pasta, dados e atualizações próprios. Para trazer seus perfis, exporte um backup na outra edição e importe aqui (aba Perfis).

## Novidades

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

## What's new

- **Automatic updates.** In Options → Updates, the app checks GitHub for new versions (1 minute after start and every 12 hours), notifies you and installs them in one click. The installer is verified by size and by the SHA-256 that GitHub publishes. It can also install updates on its own.
- **Limit core clock** (Tuning). Caps the maximum core clock through public NVML, like `nvidia-smi -lgc`. Combined with a positive offset this is an undervolt: the same clock at lower voltage, with less heat and lower power. It can be saved in a profile.
- **Temperature protection** (Tuning). Choose a pause temperature (50–95 °C). After 3 readings in a row at that temperature, positive offsets go to 0 and the VRAM is unlocked. Once the GPU has spent 1 minute 10 °C below the limit, the tuning returns (optional).
- **Start with Windows** (Options). It can start in the tray and apply a profile automatically.
- **Status bar.** Shows whether the GPU matches the active profile, with Apply and Reset buttons.
