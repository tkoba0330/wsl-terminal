<img src="https://r2cdn.perplexity.ai/pplx-full-logo-primary-dark%402x.png" class="logo" width="120"/>

# WSL上でAmazon Linux 2023を動かす手順を作成して

WSL上でAmazon Linux 2023を動かす手順は以下の通りです。

## 前提条件

- WSL2がインストール済み
- Docker Desktopがインストール済み


## 1. Amazon Linux 2023のDockerイメージを取得

WSLまたはPowerShellで以下を実行します。

```sh
docker pull amazonlinux:2023
```

または、公式配布サイトからイメージ（tar.xz形式）をダウンロードしてもOKです[^5]。

## 2. コンテナを起動し、IDを確認

```sh
docker run -it amazonlinux:2023 uname -a
docker ps -lq  # 直前に起動したコンテナIDを取得
```


## 3. コンテナをtarファイルにエクスポート

```sh
docker export -o amazonlinux2023.tar <コンテナID>
```

（例: `docker export -o amazonlinux2023.tar f3ac9bc8339d`）

## 4. 必要に応じて圧縮形式を変換

もしtar.xz形式で取得した場合は、WSLが受け付けるtar.gzに変換します[^2][^5]。

```sh
xz -d -c al2023-container-2023.x.xxxx.tar.xz | gzip > rootfs.tar.gz
```


## 5. Windows上の任意のディレクトリにtarファイルを配置

例:
`C:\Users\<ユーザー名>\Desktop\amazonlinux\amazonlinux2023.tar`

## 6. PowerShellからWSLにインポート

```powershell
wsl --import AmazonLinux2023 <インストール先フォルダ> <tarファイルのパス>
```

例:

```powershell
wsl --import AmazonLinux2023 C:\Users\<ユーザー名>\Desktop\amazonlinux\ C:\Users\<ユーザー名>\Desktop\amazonlinux\amazonlinux2023.tar
```


## 7. Amazon Linux 2023を起動

```powershell
wsl -d AmazonLinux2023
```

`cat /etc/os-release` でAmazon Linux 2023であることを確認できます[^3]。

## 8. 必要なパッケージをインストール

初期状態では最低限のコマンドしか入っていません。以下のように追加インストールします[^2]。

```sh
dnf install shadow-utils iproute util-linux-core openssh-clients bind-utils passwd sudo vim procps-ng
```


## 注意点

- デフォルトでrootユーザーで起動されます。必要に応じて一般ユーザーを作成してください[^2]。
- mountコマンド等一部コマンドが不足している場合は、Dockerfile等で事前に追加してからエクスポートすると便利です[^1][^6]。

---

この手順でWSL上でAmazon Linux 2023を利用できます。

<div style="text-align: center">⁂</div>

[^1]: https://zenn.dev/the_exile/articles/79e292e7b4c99e

[^2]: https://qiita.com/kazuhidet/items/798e5a6c07fe66665d3d

[^3]: https://blog.bedrock.day/2123b0e5faf9ed8e7a71

[^4]: https://repost.aws/ja/questions/QUPUr285MrTCubTwevxdbY9Q/amazon-linux-2023-on-windows-subsystem-for-linux-wsl?sc_ichannel=ha\&sc_ilang=en\&sc_isite=repost\&sc_iplace=hp\&sc_icontent=QUPUr285MrTCubTwevxdbY9Q\&sc_ipos=15

[^5]: https://qiita.com/10sz/items/52c27a5e67aaa55df9fe

[^6]: https://zenn.dev/junkor/articles/90134854dce184

[^7]: https://docs.aws.amazon.com/ja_jp/simspaceweaver/latest/userguide/setting-up_local_wsl.html

[^8]: https://www.netmarvs.com/archives/6161

