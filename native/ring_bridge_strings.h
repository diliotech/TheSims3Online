#pragma once
#include "game_ui_language.h"

struct RingBridgeStrings {
    const wchar_t* title;
    const wchar_t* alert;
    const wchar_t* managedFailure;
    const wchar_t* ringTimeout;
    const wchar_t* relayTimeout;
    const wchar_t* isolatedProfile;
    const wchar_t* baseGameFilter;
    const wchar_t* networkConfig;
    const wchar_t* simCreationCanceled;
    const wchar_t* baseGameRequired;
};

inline const RingBridgeStrings& RingBridgeWords() {
    static const RingBridgeStrings words[] = {
        {
            L"The Sims 3 Multiplayer - Error",
            L"This game instance cannot continue.\r\n\r\n%s\r\n\r\nCode: %s\r\n\r\nSelect OK to close this game instance.",
            L"The multiplayer mod encountered an error. See the log for details.",
            L"The multiplayer scripts did not start within the loading time limit.",
            L"The connection to the multiplayer server was lost or the server stopped responding.",
            L"The isolated temporary profile could not be activated.",
            L"Base-game-only mode could not be activated on this version of the game.",
            L"The multiplayer server configuration is invalid or incomplete.",
            L"Sim creation was canceled. Start a new session to create your Sim.",
            L"Multiplayer requires the base game only. Start the game from the updated multiplayer launcher."
        },
        {
            L"The Sims 3 Multiplayer - Falha",
            L"Esta instância do jogo não pode continuar.\r\n\r\n%s\r\n\r\nCódigo: %s\r\n\r\nClique em OK para encerrar esta instância.",
            L"O mod multijogador encontrou uma falha. Consulte o registro para ver os detalhes.",
            L"Os scripts do multijogador não iniciaram dentro do tempo limite de carregamento.",
            L"A conexão com o servidor multijogador foi perdida ou o servidor parou de responder.",
            L"Não foi possível ativar o perfil temporário isolado.",
            L"Não foi possível ativar o modo somente jogo base nesta versão do jogo.",
            L"A configuração do servidor multijogador é inválida ou incompleta.",
            L"A criação do Sim foi cancelada. Inicie uma nova sessão para criar seu Sim.",
            L"O modo multijogador exige apenas o jogo base. Inicie o jogo pelo launcher multijogador atualizado."
        },
        {
            L"The Sims 3 Multiplayer - Error",
            L"Esta instancia del juego no puede continuar.\r\n\r\n%s\r\n\r\nCódigo: %s\r\n\r\nPulsa Aceptar para cerrar esta instancia.",
            L"El mod multijugador encontró un error. Consulta el registro para ver los detalles.",
            L"Los scripts del multijugador no se iniciaron dentro del tiempo de carga permitido.",
            L"Se perdió la conexión con el servidor multijugador o el servidor dejó de responder.",
            L"No se pudo activar el perfil temporal aislado.",
            L"No se pudo activar el modo de juego base en esta versión del juego.",
            L"La configuración del servidor multijugador no es válida o está incompleta.",
            L"Se canceló la creación del Sim. Inicia una nueva sesión para crear tu Sim.",
            L"El modo multijugador requiere únicamente el juego base. Inicia el juego desde el lanzador multijugador actualizado."
        }
    };
    const GameUiLanguage language = ReadGameUiLanguage();
    return words[language == GameUiLanguage::Portuguese ? 1 : language == GameUiLanguage::Spanish ? 2 : 0];
}

inline const wchar_t* ManagedFailureWords(const RingBridgeStrings& words, const wchar_t* code) {
    if (!wcscmp(code, L"PLAYER_CREATION_CANCELED")) return words.simCreationCanceled;
    if (!wcscmp(code, L"BASE_GAME_REQUIRED")) return words.baseGameRequired;
    return words.managedFailure;
}
