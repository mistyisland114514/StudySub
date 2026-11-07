"""Select the user desktop app or Edge's Native Messaging mode."""

from __future__ import annotations

import sys


def main() -> None:
    if any(argument == "--parent-window" or argument.startswith("--parent-window=") for argument in sys.argv[1:]):
        from studysub.native_host import main as native_host_main

        native_host_main()
    else:
        from studysub.desktop import main as desktop_main

        desktop_main()


if __name__ == "__main__":
    main()
