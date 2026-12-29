"""Fischer — a Discord deobfuscation, ticket and moderation bot.

The package is a straight re-implementation of the original Rust bot with the
same commands, permissions and persisted state, but every reply is now a
Discord embed and the hot paths (HTTP, subprocesses, scheduled work) are fully
asynchronous.
"""

__all__ = ["__version__"]

__version__ = "2.0.0"
