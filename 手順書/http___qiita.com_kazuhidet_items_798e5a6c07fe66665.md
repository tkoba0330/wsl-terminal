<img src="https://r2cdn.perplexity.ai/pplx-full-logo-primary-dark%402x.png" class="logo" width="120"/>

# http://qiita.com/kazuhidet/items/798e5a6c07fe66665d3dの「一般ユーザーの追加」手順を追加してください

承知しました！
ご指定のQiita記事「WSL2でAmazon Linux 2023を使う」の「一般ユーザーの追加」手順を、先ほどの手順に追加します。

---

## WSL上でAmazon Linux 2023を動かす手順（一般ユーザー追加付き）

### 1. Amazon Linux 2023のDockerイメージを取得

```sh
docker pull amazonlinux:2023
```

### 2. コンテナを起動し、IDを確認

```sh
docker run -it amazonlinux:2023 uname -a
docker ps -lq  # 直前に起動したコンテナIDを取得
```

#### 2.1. Amazon linux 2023の標準パッケージをインストール

コンテナ内で以下のコマンドを実行します。

```sh
dnf install shadow-utils iproute util-linux-core openssh-clients bind-utils passwd sudo vim procps-ng tar
```

#### 2.2. 一般ユーザーの作成

例としてユーザー名を `ec2-user` とします。

```sh
useradd -m ec2-user
passwd ec2-user
```

（パスワードを入力）

#### 2.3. sudo権限の付与

`wheel`グループにユーザーを追加します。

```sh
usermod -aG wheel ec2-user
```

#### 2.4. sudoの設定確認（必要に応じて）

Amazon Linux 2023では、`/etc/sudoers` で `wheel` グループにsudo権限が与えられているはずですが、念のため下記の行がコメントアウトされていないか確認します。

```sh
cat /etc/sudoers | grep wheel
```

以下の行が有効になっていることを確認：

```
%wheel  ALL=(ALL)       ALL
```

#### 2.5. 一般ユーザーでログイン

```sh
su - ec2-user
```

### 3. コンテナをtarファイルにエクスポート

```sh
docker export -o amazonlinux2023.tar <コンテナID>
```

### 4. （必要に応じて）tarファイルを所定の場所に移動

例:
`C:\Users\<ユーザー名>\Desktop\amazonlinux\amazonlinux2023.tar`

### 5. PowerShellからWSLにインポート

```powershell
wsl --import AmazonLinux2023 <インストール先フォルダ> <tarファイルのパス>
```

### 6. Amazon Linux 2023を起動

```powershell
wsl -d AmazonLinux2023
```

---

これで、WSL上のAmazon Linux 2023に一般ユーザーを作成し、sudo権限を持たせることができます。
ご参考になれば幸いです！

<div style="text-align: center">⁂</div>

[^1]: 798e5a6c07fe66665d3d

