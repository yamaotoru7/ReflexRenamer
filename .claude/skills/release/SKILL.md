---
name: release
description: Reflex Renamer の版を上げて GitHub にリリースする。引数なしなら版の末尾の数を 1 上げ（0.1.0 → 0.1.1）、引数に版（例 0.2.0）があればその版にする。版の書き換えを 1 つのコミットにしてタグを付け、インストーラーのビルド・push・GitHub Release の作成とインストーラーの添付まで行う。
---

# 版を上げてリリースする

このスキルを呼んだことが、コミット・タグ・push・リリースの依頼にあたる。補助スクリプトはこのフォルダにある。

```sh
python -I .claude/skills/release/release.py current       # 今の版
python -I .claude/skills/release/release.py bump [版]     # 版を書き換えて新しい版を出す（省略で末尾の数を +1）
pwsh tools/build-installer.ps1                             # .work/installer/ReflexRenamer-Setup-<版>.exe を作る
gh release create v<版> <setup.exe> -R yamaotoru7/ReflexRenamer --title "Reflex Renamer <版>" --notes-file <ノート>
```

リリース先は GitHub の yamaotoru7/ReflexRenamer だけ（remote の origin。開発の履歴もそのまま公開している）。README のインストール手順は、ここの Releases からインストーラーを落とすように案内している。

## 手順

1. **確かめる**：`git status` がきれいで、ブランチが main であること。汚れていたら止めて、何が残っているかをユーザーに伝える（勝手にコミットしない）。`git fetch origin` して origin/main より遅れていないことを見る。引数の版が今の版以下なら止めて伝える。コミットの名義が `toru <yamaotoru7@gmail.com>`（`git config user.name` / `user.email`）であること、`gh api user --jq .login` が `yamaotoru7` であることを見る。違えば止めて伝える。
2. **版を上げる**：`bump`（引数に版があれば `bump <版>`）。出力が新しい版。`src/ReflexRenamer/ReflexRenamer.csproj` と `installer/ReflexRenamer.iss` が変わる。
3. **ビルドとテスト**：`dotnet build -c Release` のあと `dotnet test -c Release --no-build`（全部成功すること。テストは `FlexRenamer/` の原本と日本語の Windows を前提にする。原本が無くて失敗するならユーザーに伝えて止める）。続けて `pwsh tools/build-installer.ps1`（数分。timeout は長めに）。`.work/installer/ReflexRenamer-Setup-<版>.exe` ができたことを見る。bin\Release の ReflexRenamer が動いていてファイルがつかまれたら、ユーザーに閉じてもらう（taskkill しない）。失敗したら版の書き換えを `git checkout -- src/ReflexRenamer/ReflexRenamer.csproj installer/ReflexRenamer.iss` で戻して止める。
4. **リリースノートを書く**：前のタグから今までのコミット（`git log --format=%B v<前の版>..HEAD`）を読み、ユーザーに見える変更を日本語でまとめる。形：1 行目に「Reflex Renamer <版>。」、空行、`- **見出し**：内容` の箇条書き。スキル、テスト、比較ツール（`tools/FrTools`）、docs など開発用の変更は書かない。スクラッチパッドに `release-<版>.md` として書く（Bash のヒアドキュメントはバックスラッシュを潰すので Write で）。書いたノートをユーザーに見せてから先に進む必要はない（報告で要点を伝える）。
5. **1 つのコミットにしてタグを付ける**：版の書き換えをコミットする。メッセージは件名「Reflex Renamer <版>」、空行、本文に「リリースのため版を上げる。」と、変えたファイルの箇条書き（csproj の `<Version>`、iss の `AppVersion`）。注釈付きタグ `git tag -a v<版> -m "Reflex Renamer <版>"`。リリースのためのコミットはこの 1 つだけにする。
6. **push する**：環境変数 `GIT_TERMINAL_PROMPT=0` を付けて `git -c credential.helper= -c "credential.helper=!gh auth git-credential" push origin main v<版>`（gh の yamaotoru7 の認証をこの push にだけ使う。global の設定は変えない）。認証で止まったら（`gh auth status` が切れているなど）、ユーザーに `gh auth login` してもらってから続ける。
7. **リリースする**：`gh release create v<版> .work/installer/ReflexRenamer-Setup-<版>.exe -R yamaotoru7/ReflexRenamer --title "Reflex Renamer <版>" --notes-file <ノートのパス>`。失敗しても直すコミットは足さず、失敗したことを報告する（直し方はユーザーに聞く）。
8. **記録しない**：リリースしたことを README や docs に書かない（タグとリリースのページで分かる）。
9. **報告**：版、タグ、URL（`https://github.com/yamaotoru7/ReflexRenamer/releases/tag/v<版>`）、ノートの要点を日本語で短く伝える。

## 決まり

- 途中で失敗したら、そこまでにしたこと（書き換えた版、作ったタグ、push したか、作ったリリース）をそのまま報告して止める。タグや push の取り消しはユーザーに聞いてから。
- `gh release create` が「リリースはもうある」で止まったら、二重に作らない。そのリリースを見るようユーザーに伝える。
