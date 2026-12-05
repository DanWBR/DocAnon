---
layout: default
title: Linha de comando
nav_order: 12
---

# Linha de comando
{: .no_toc }

1. TOC
{:toc}

A linha de comando `docanon` faz o mesmo trabalho do aplicativo, mas não tem a etapa de revisão. Ela serve para processar muitos arquivos de uma vez, para scripts e para conferir o resultado da detecção. Como não há revisão, confira sempre a saída antes de enviar o texto a uma IA.

Se você instalou o DocAnon com a opção de PATH, chame `docanon` de qualquer terminal. Se não, chame o executável `docanon.exe` que fica na pasta `cli` da instalação.

## Comandos

| Comando | O que faz |
|---|---|
| `extract` | mostra o texto extraído, sem detectar nada |
| `detect` | lista os dados sensíveis encontrados, sem alterar nada |
| `anonymize` | anonimiza os documentos e grava o texto, as imagens tarjadas e a sessão cifrada |
| `reidentify` | restaura os valores reais na resposta da IA |
| `anonymize-folder` | anonimiza todos os documentos de uma pasta numa segunda pasta com a mesma estrutura |
| `reidentify-folder` | restaura os valores reais nos arquivos que a IA criou ou modificou na pasta anonimizada |
| `sessions` | lista as sessões salvas |
| `profiles` | lista os perfis de empresa salvos |
| `import-profile` | grava um perfil em JSON ou uma cópia exportada como perfil cifrado, que o aplicativo passa a listar |
| `export-profile` | grava uma cópia do perfil cifrada com senha, que abre em qualquer computador |
| `inspect` | mostra as entidades e os fatores de uma sessão |
| `render` | desenha uma página de PDF em PNG, por exemplo para recortar o logotipo |

## Opções

| Opção | Comandos | Significado |
|---|---|---|
| `--sessao <rótulo ou arquivo>` | anonymize, reidentify, inspect | sessão a usar; em `anonymize`, ela é criada se não existir |
| `--senha <senha>` | todos que abrem cofres | senha do cofre; sem ela, o cofre usa a proteção do usuário do Windows |
| `--perfil <arquivo>` | detect, anonymize | perfil de empresa, em JSON ou `.docprofile` |
| `--saida <pasta>` | anonymize | pasta dos arquivos gerados; o padrão é `anonimizado` |
| `--saida <pasta>` | anonymize-folder, reidentify-folder | pasta de saída; o padrão é a pasta de entrada com o sufixo `-anon` ou `-restaurado` |
| `--sobrescrever` | reidentify-folder | substitui os arquivos que já existem na pasta de saída; sem ela, o arquivo restaurado ganha `.restaurado` no nome |
| `--sem-imagens` | anonymize | exporta só o texto |
| `--sem-ner` | detect, anonymize | não usa o modelo de reconhecimento de nomes |
| `--diagramas auto\|todas\|nunca` | extract, detect, anonymize | quais páginas de PDF tratar como desenho |
| `--llm <modelo>` | detect, anonymize | liga as sugestões e a auditoria do Ollama local |
| `--llm-visao <modelo>` | anonymize | liga a conferência das imagens por um modelo de visão |
| `--aceitar-llm` | detect, anonymize | aplica as sugestões do LLM sem revisão |
| `--json` | detect | saída em JSON, com cada trecho, tipo, detector e confiança |
| `--entrada <arquivo>` | reidentify | arquivo que a IA produziu (TXT, MD, CSV, JSON, XML, HTML, DOCX, PPTX, XLSX ou PDF); sem ele, a resposta é lida da entrada padrão |
| `--arquivo-saida <arquivo>` | reidentify | grava o arquivo restaurado nesse caminho; sem ele, o texto de um TXT ou MD vai para a saída padrão, e os outros formatos ganham um arquivo `.restaurado` ao lado do original |
| `--raiz <pasta>` | todos que usam cofres | pasta dos cofres, no lugar de `%LOCALAPPDATA%\DocAnon` |
| `--pagina <n>` e `--png <arquivo>` | render | página a desenhar e arquivo de saída |
| `--destino <arquivo>` | export-profile | arquivo da cópia exportada |
| `--senha-arquivo <senha>` | export-profile, import-profile | senha da cópia exportada; também pode vir de `DOCANON_SENHA_PERFIL` |

A senha também pode vir da variável de ambiente `DOCANON_SENHA`, o que evita deixá-la no histórico do terminal.

## Exemplos

Ver o que seria anonimizado num relatório:

```powershell
docanon detect relatorio.pdf --perfil cliente-x.json
```

Anonimizar um relatório e um desenho na mesma sessão:

```powershell
docanon anonymize relatorio.pdf desenho.pdf --sessao estudo-tocha --perfil cliente-x.json --saida .\para-ia
```

Anonimizar com o LLM local, aceitando as sugestões:

```powershell
docanon anonymize relatorio.docx --sessao estudo-tocha --llm gemma4:latest --llm-visao qwen3.5:9b --aceitar-llm
```

Restaurar a resposta da IA:

```powershell
docanon reidentify --sessao estudo-tocha --entrada resposta.md --arquivo-saida resposta-real.md
```

Restaurar um relatório em Word que a IA escreveu, que fica gravado como `relatorio-ia.restaurado.docx`:

```powershell
docanon reidentify --sessao estudo-tocha --entrada relatorio-ia.docx
```

Transformar um perfil em JSON num perfil cifrado do aplicativo:

```powershell
docanon import-profile cliente-x.json
```

Ver o conteúdo de uma sessão:

```powershell
docanon inspect --sessao estudo-tocha
```

## Trabalhar numa pasta inteira

Os comandos `anonymize-folder` e `reidentify-folder` servem para deixar uma IA trabalhar numa pasta de documentos, por exemplo um agente que lê os arquivos, edita alguns e cria outros.

```powershell
docanon anonymize-folder .\projeto --sessao cliente-x --perfil perfil.json
# a IA trabalha em .\projeto-anon
docanon reidentify-folder .\projeto-anon --sessao cliente-x
# os arquivos novos e os modificados ficam em .\projeto-anon-restaurado
```

**Ida:** o `anonymize-folder` lê todos os arquivos da pasta e das subpastas e grava a pasta anonimizada com a mesma estrutura. Ele trabalha em dois passos. Primeiro detecta os dados sensíveis de todos os arquivos e depois anonimiza cada um, de modo que um nome encontrado só no último arquivo também é trocado no primeiro, e um número escalado num relatório também é escalado onde aparece sem unidade em outro arquivo.

- DOCX, XLSX, PPTX, CSV, TXT e MD saem no mesmo formato e com o mesmo nome.
- Um PDF sai como PDF só de imagens, com o texto anonimizado num arquivo `.pdf.md` ao lado.
- Uma imagem sai como PNG tarjado, com o texto lido por OCR num arquivo `.png.md` ao lado.
- Os outros formatos que o DocAnon lê (DWSIM, DXF, SVG) saem como um arquivo `.md` com o texto e, quando há desenho, as imagens `.pNN.png`.
- Os nomes das pastas e dos arquivos passam pelos detectores de formato, pelo perfil e pelos valores da sessão. O modelo de NER não lê os nomes, então um nome de pessoa ou de projeto só é trocado no nome do arquivo se também aparecer no conteúdo de algum documento ou no perfil.
- Os arquivos em formatos que o DocAnon não lê não são copiados, e o comando lista cada um.

A sessão guarda, cifrados, o caminho original de cada arquivo gravado e o hash do conteúdo. A pasta anonimizada não recebe nenhum arquivo de controle.

**Volta:** o `reidentify-folder` compara a pasta com o que a sessão gravou.

- Um arquivo que não mudou é ignorado, porque o original já está na pasta de origem.
- Um arquivo modificado é restaurado e gravado com o caminho e o nome originais.
- Um arquivo novo é restaurado e gravado na pasta original correspondente. Os marcadores no nome do arquivo e das pastas novas também são restaurados.
- Arquivos de texto em qualquer extensão (código, YAML, LaTeX) são restaurados como texto. Um arquivo binário em formato que o DocAnon não restaura é copiado como está.
- O comando lista os arquivos que a IA apagou, pelo caminho original, e não apaga nada.

A pasta de saída é separada da pasta de origem, para que você compare antes de substituir os originais. Se você apontar `--saida` para a pasta de origem, use `--sobrescrever` para substituir os arquivos modificados.

Num arquivo modificado, cada marcador volta como a forma mais longa do nome que a sessão viu. Se o original dizia "Sr. Mendes" e a sessão conhece "Carlos Eduardo Mendes", o arquivo restaurado traz o nome completo nesse ponto.

## Códigos de saída

| Código | Significado |
|---|---|
| 0 | tudo certo |
| 2 | `anonymize` ou `anonymize-folder` terminou, mas a checagem de vazamento encontrou valores reais na saída |
| 3 | `reidentify` ou `reidentify-folder` terminou, mas havia marcadores que não existem na sessão |
| 1 | o comando não pôde ser executado, por exemplo por senha errada ou arquivo inexistente; a mensagem de erro diz o motivo |

Em scripts, trate o código 2 como um sinal para revisar a saída antes de enviá-la.
