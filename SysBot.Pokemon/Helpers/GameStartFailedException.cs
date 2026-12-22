using System;

namespace SysBot.Pokemon;

/// <summary>
/// The game did not reach the overworld after being started (update prompt, error dialog, HOME menu, frozen launch).
/// Thrown by a game's StartGame when its bounded wait runs out, so the caller can close and start the game again
/// instead of waiting forever.
/// </summary>
public sealed class GameStartFailedException(string message) : Exception(message);
