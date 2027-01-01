# Language servers and debuggers of several languages, for the tests of the coding tools in a container.
FROM docker.io/library/golang:1 AS go
RUN GOBIN=/out go install golang.org/x/tools/gopls@latest && GOBIN=/out go install github.com/go-delve/delve/cmd/dlv@latest
FROM docker.io/library/node:22-trixie
COPY --from=go /usr/local/go /usr/local/go
COPY --from=go /out/ /usr/local/bin/
ENV PATH=/usr/local/go/bin:/usr/local/sbin:/usr/local/bin:/usr/sbin:/usr/bin:/sbin:/bin
RUN apt-get update && apt-get install -y --no-install-recommends gdb clangd make gcc libc6-dev git shellcheck python3-pip ruby ruby-dev
RUN npm install -g pyright basedpyright typescript-language-server vscode-langservers-extracted yaml-language-server @biomejs/biome bash-language-server
RUN pip install --break-system-packages debugpy ruff "python-lsp-server[all]" && gem install debug
