PoB2 Upgrade Finder — Extensão do Navegador (Companion)
========================================================

Esta extensão conecta o app local à sua sessão já logada em pathofexile.com
para liberar os limites de conta autenticada e filtros completos no Trade2.
Ela NÃO lê, NÃO copia e NÃO envia seu POESESSID ou cookies — as buscas rodam
diretamente no seu navegador e falam apenas com ws://127.0.0.1:5080.

Chrome / Brave / Edge / Opera / Vivaldi
---------------------------------------
1. Abra chrome://extensions (ou brave://extensions / edge://extensions).
2. Ative o "Modo do desenvolvedor" (canto superior direito).
3. Clique em "Carregar sem compactação" ("Load unpacked").
4. Selecione a pasta: extension\chrome
5. Deixe uma aba logada em https://www.pathofexile.com/trade2 (uma vez já basta).

Firefox (109+)
--------------
1. Abra about:debugging#/runtime/this-firefox
2. Clique em "Carregar extensão temporária..." ("Load Temporary Add-on...").
3. Selecione o arquivo: extension\firefox\manifest.json
4. Se o Firefox pedir permissão de host para pathofexile.com, clique no ícone
   da extensão e use o botão "Permitir pathofexile.com".

Obs.: No Firefox, extensões não assinadas ficam ativas até fechar o navegador
(basta recarregar o manifest.json quando abrir o Firefox de novo).
