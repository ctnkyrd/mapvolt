# Formula of the tap ctnkyrd/homebrew-tap. This copy is the source: render-formula.sh fills in the version and the
# checksums from the SHA256SUMS of a release, and the result is committed to the tap by hand.
class Mapvolt < Formula
  desc "Map server for PostGIS, with WMS"
  homepage "https://github.com/ctnkyrd/mapvolt"
  version "0.1.0-alpha.4"
  license "Apache-2.0"

  # Built files of the release, with the .NET runtime inside. Nothing is compiled here, and .NET is not needed.
  on_macos do
    on_arm do
      url "https://github.com/ctnkyrd/mapvolt/releases/download/v#{version}/mapvolt-#{version}-osx-arm64.tar.gz"
      sha256 "REPLACE_WITH_SHA256_OF_OSX_ARM64"
    end
    on_intel do
      url "https://github.com/ctnkyrd/mapvolt/releases/download/v#{version}/mapvolt-#{version}-osx-x64.tar.gz"
      sha256 "REPLACE_WITH_SHA256_OF_OSX_X64"
    end
  end

  on_linux do
    on_arm do
      url "https://github.com/ctnkyrd/mapvolt/releases/download/v#{version}/mapvolt-#{version}-linux-arm64.tar.gz"
      sha256 "REPLACE_WITH_SHA256_OF_LINUX_ARM64"
    end
    on_intel do
      url "https://github.com/ctnkyrd/mapvolt/releases/download/v#{version}/mapvolt-#{version}-linux-x64.tar.gz"
      sha256 "REPLACE_WITH_SHA256_OF_LINUX_X64"
    end
  end

  # The tags of the repository, because the latest release of GitHub never is a pre-release.
  livecheck do
    url "https://github.com/ctnkyrd/mapvolt.git"
    regex(/^v?(\d+(?:\.\d+)+(?:-(?:alpha|beta|rc)\.\d+)?)$/i)
    strategy :git
  end

  def install
    # The start script finds lib/ beside its real place, also through the link in bin.
    libexec.install "mapvolt", "lib"
    bin.install_symlink libexec/"mapvolt"
    doc.install "README.txt", "NOTICE", "THIRD-PARTY-NOTICES.md", "licenses"
    prefix.install "LICENSE"
  end

  def caveats
    <<~EOS
      Mapvolt listens on 127.0.0.1:8080. Without clients in the document every layer is public. Start it with:
        mapvolt serve --config mapvolt.yaml
    EOS
  end

  test do
    assert_match "mapvolt #{version}", shell_output("#{bin}/mapvolt --version")

    # Without a configuration document the server starts with no layers, and needs no database. It then needs a data
    # directory that this user can write: the default one is not.
    ENV["MAPVOLT_DATA_DIR"] = (testpath/"data").to_s
    port = free_port
    ENV["MAPVOLT_LISTEN"] = "127.0.0.1:#{port}"
    pid = spawn bin/"mapvolt", "serve", [:out, :err] => (testpath/"server.log").to_s
    begin
      sleep 1
      ready = false
      30.times do
        ready = quiet_system bin/"mapvolt", "health"
        break if ready

        sleep 1
      end
      assert ready, "mapvolt did not answer on port #{port}: #{(testpath/"server.log").read}"
      assert_match "WMS_Capabilities",
                   shell_output("curl --silent --fail 'http://127.0.0.1:#{port}/wms?SERVICE=WMS&REQUEST=GetCapabilities'")
    ensure
      Process.kill("TERM", pid)
      Process.wait(pid)
    end
  end
end
