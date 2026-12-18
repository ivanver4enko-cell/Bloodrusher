package ru.bloodrusher.auth;

import org.bukkit.Bukkit;
import org.bukkit.ChatColor;
import org.bukkit.NamespacedKey;
import org.bukkit.entity.Player;
import org.bukkit.persistence.PersistentDataType;
import org.bukkit.event.EventHandler;
import org.bukkit.event.Listener;
import org.bukkit.event.block.BlockBreakEvent;
import org.bukkit.event.block.BlockPlaceEvent;
import org.bukkit.event.entity.EntityDamageEvent;
import org.bukkit.event.entity.EntityPickupItemEvent;
import org.bukkit.event.entity.FoodLevelChangeEvent;
import org.bukkit.event.inventory.InventoryClickEvent;
import org.bukkit.event.inventory.InventoryDragEvent;
import org.bukkit.event.player.AsyncPlayerChatEvent;
import org.bukkit.event.player.PlayerCommandPreprocessEvent;
import org.bukkit.event.player.PlayerDropItemEvent;
import org.bukkit.event.player.PlayerInteractEntityEvent;
import org.bukkit.event.player.PlayerInteractEvent;
import org.bukkit.event.player.PlayerJoinEvent;
import org.bukkit.event.player.PlayerMoveEvent;
import org.bukkit.event.player.PlayerQuitEvent;
import org.bukkit.event.player.PlayerSwapHandItemsEvent;
import org.bukkit.plugin.messaging.PluginMessageListener;
import org.bukkit.plugin.java.JavaPlugin;

import java.io.File;
import java.util.Map;
import java.util.UUID;
import java.util.concurrent.ConcurrentHashMap;
import java.util.logging.Level;
import java.util.regex.Pattern;

public final class BloodrusherAuthPlugin extends JavaPlugin implements Listener, PluginMessageListener {
    private static final String CHANNEL = "bloodrusher:auth";
    private static final Pattern TOKEN_PATTERN = Pattern.compile("^BR1:([A-Za-z0-9_-]{40,100})$");
    private static final Pattern NICK_PATTERN = Pattern.compile("^[A-Za-z0-9_]{3,16}$");

    private final Map<UUID, PlayerState> pending = new ConcurrentHashMap<>();
    private AuthDatabase database;
    private ApiServer apiServer;

    @Override
    public void onEnable() {
        saveDefaultConfig();

        try {
            int sessionDays = getConfig().getInt("api.session-days", 30);
            int ticketSeconds = getConfig().getInt("api.ticket-seconds", 90);
            int requestsPerMinute = getConfig().getInt("api.requests-per-minute", 12);
            String bindAddress = getConfig().getString("api.bind-address", "0.0.0.0");
            int port = getConfig().getInt("api.port", 25998);

            database = new AuthDatabase(
                    new File(getDataFolder(), "bloodrusher.db").toPath(),
                    sessionDays,
                    ticketSeconds);
            database.initialize();

            apiServer = new ApiServer(database, bindAddress, port, requestsPerMinute, getLogger());
            apiServer.start();
            getLogger().info("Bloodrusher ID API listening on " + bindAddress + ":" + port);
        } catch (Exception exception) {
            getLogger().log(Level.SEVERE,
                    "Could not start Bloodrusher ID API. Check the configured host and port.", exception);
            getServer().getPluginManager().disablePlugin(this);
            return;
        }

        getServer().getPluginManager().registerEvents(this, this);
        getServer().getMessenger().registerIncomingPluginChannel(this, CHANNEL, this);
        getServer().getMessenger().registerOutgoingPluginChannel(this, CHANNEL);

        getLogger().info("BloodrusherAuth 0.3.1 enabled. Accounts and game tickets are hosted by this plugin.");
    }

    @Override
    public void onDisable() {
        if (apiServer != null) {
            apiServer.close();
            apiServer = null;
        }

        for (Player player : Bukkit.getOnlinePlayers()) {
            PlayerState state = pending.remove(player.getUniqueId());
            if (state != null) {
                restore(player, state);
            }
        }

        getServer().getMessenger().unregisterIncomingPluginChannel(this, CHANNEL, this);
        getServer().getMessenger().unregisterOutgoingPluginChannel(this, CHANNEL);
    }

    @EventHandler
    public void onJoin(PlayerJoinEvent event) {
        Player player = event.getPlayer();
        event.setJoinMessage(null);

        PlayerState state = new PlayerState(player.getWalkSpeed(), player.getFlySpeed(),
                player.getAllowFlight(), player.isFlying(), player.isInvulnerable(), player.isCollidable());
        pending.put(player.getUniqueId(), state);

        player.setWalkSpeed(0.0f);
        player.setFlySpeed(0.0f);
        player.setInvulnerable(true);
        player.setCollidable(false);

        for (Player other : Bukkit.getOnlinePlayers()) {
            if (other.equals(player)) {
                continue;
            }
            other.hidePlayer(this, player);
            player.hidePlayer(this, other);
        }

        player.sendMessage(ChatColor.YELLOW + "[Bloodrusher] Проверяем пропуск лаунчера...");
        int seconds = Math.max(5, getConfig().getInt("auth-timeout-seconds", 15));
        Bukkit.getScheduler().runTaskLater(this, () -> {
            PlayerState stillPending = pending.remove(player.getUniqueId());
            if (stillPending != null && player.isOnline()) {
                player.kickPlayer(ChatColor.RED + "Вход доступен только через Bloodrusher Launcher.");
            }
        }, seconds * 20L);
    }

    @Override
    public void onPluginMessageReceived(String channel, Player player, byte[] message) {
        if (!CHANNEL.equals(channel) || player == null || !pending.containsKey(player.getUniqueId())) {
            return;
        }

        if (message == null || message.length > 256) {
            deny(player, "Некорректный пакет авторизации.");
            return;
        }

        String payload = decodePluginMessage(message).strip();
        var matcher = TOKEN_PATTERN.matcher(payload);
        boolean validNickname = NICK_PATTERN.matcher(player.getName()).matches();
        if (!matcher.matches() || !validNickname) {
            String prefix = message.length == 0 ? "empty" : String.format("0x%02X", message[0] & 0xFF);
            getLogger().warning("Rejected launcher auth payload: nicknameValid=" + validNickname
                    + ", payloadBytes=" + message.length + ", firstByte=" + prefix
                    + ", decodedPrefix=" + (payload.length() >= 4 ? payload.substring(0, 4) : payload));
            deny(player, "Некорректный пропуск Bloodrusher.");
            return;
        }

        UUID playerId = player.getUniqueId();
        String nickname = player.getName();
        String ticket = matcher.group(1);
        Bukkit.getScheduler().runTaskAsynchronously(this,
                () -> verifyTicket(playerId, nickname, ticket));
    }

    /**
     * Fabric PacketCodecs.STRING serializes a Minecraft VarInt byte length
     * before the UTF-8 string. Bukkit's plugin-message callback exposes the
     * custom-payload body as bytes, so accept both that wire representation
     * and a raw UTF-8 payload for compatibility with older clients.
     */
    private static String decodePluginMessage(byte[] message) {
        String raw = new String(message, java.nio.charset.StandardCharsets.UTF_8);
        if (raw.startsWith("BR1:")) {
            return raw;
        }

        // Minecraft string encoding: VarInt byte length followed by UTF-8 bytes.
        int cursor = 0;
        int length = 0;
        int shift = 0;
        boolean terminated = false;
        while (cursor < message.length && shift <= 21) {
            int value = message[cursor++] & 0xFF;
            length |= (value & 0x7F) << shift;
            if ((value & 0x80) == 0) {
                terminated = true;
                break;
            }
            shift += 7;
        }
        if (terminated && length >= 0 && length == message.length - cursor) {
            return new String(message, cursor, length, java.nio.charset.StandardCharsets.UTF_8);
        }

        // Compatibility with a two-byte, big-endian length prefix.
        if (message.length >= 2) {
            int legacyLength = ((message[0] & 0xFF) << 8) | (message[1] & 0xFF);
            if (legacyLength == message.length - 2) {
                return new String(message, 2, legacyLength, java.nio.charset.StandardCharsets.UTF_8);
            }
        }

        return raw;
    }

    private void verifyTicket(UUID playerId, String nickname, String ticket) {
        AuthDatabase.ProfileRecord profile = null;
        try {
            profile = database.consumeTicket(ticket, nickname);
        } catch (Exception exception) {
            getLogger().log(Level.WARNING, "Local ticket verification failed.", exception);
        }

        AuthDatabase.ProfileRecord verifiedProfile = profile;
        Bukkit.getScheduler().runTask(this, () -> {
            Player player = Bukkit.getPlayer(playerId);
            if (player == null || !player.isOnline() || !pending.containsKey(playerId)) {
                return;
            }

            if (verifiedProfile == null) {
                deny(player, "Пропуск истёк, уже использован или не принадлежит этому нику.");
                return;
            }

            PlayerState state = pending.remove(playerId);
            if (state != null) {
                restore(player, state);
            }

            player.getPersistentDataContainer().set(
                    new NamespacedKey(this, "profile_id"),
                    PersistentDataType.STRING,
                    verifiedProfile.id());

            for (Player other : Bukkit.getOnlinePlayers()) {
                if (other.equals(player)) {
                    continue;
                }
                other.showPlayer(this, player);
                player.showPlayer(this, other);
            }

            player.sendMessage(ChatColor.GREEN + "[Bloodrusher] Аккаунт подтверждён. Добро пожаловать!");
            Bukkit.broadcastMessage(ChatColor.GREEN + "[Bloodrusher] " + ChatColor.WHITE
                    + player.getName() + ChatColor.GRAY + " вошёл на сервер.");
            getLogger().info("Authenticated profile nickname " + verifiedProfile.nickname());
        });
    }

    private void deny(Player player, String message) {
        Bukkit.getScheduler().runTask(this, () -> {
            if (player.isOnline()) {
                player.kickPlayer(ChatColor.RED + message);
            }
        });
    }

    private boolean isPending(Player player) {
        return pending.containsKey(player.getUniqueId());
    }

    private void restore(Player player, PlayerState state) {
        player.setWalkSpeed(state.walkSpeed);
        player.setFlySpeed(state.flySpeed);
        player.setInvulnerable(state.invulnerable);
        player.setCollidable(state.collidable);
        player.setAllowFlight(state.allowFlight);
        if (state.allowFlight) {
            player.setFlying(state.flying);
        }
    }

    @EventHandler public void onMove(PlayerMoveEvent event) { if (isPending(event.getPlayer())) event.setCancelled(true); }
    @EventHandler public void onInteract(PlayerInteractEvent event) { if (isPending(event.getPlayer())) event.setCancelled(true); }
    @EventHandler public void onInteractEntity(PlayerInteractEntityEvent event) { if (isPending(event.getPlayer())) event.setCancelled(true); }
    @EventHandler public void onBreak(BlockBreakEvent event) { if (isPending(event.getPlayer())) event.setCancelled(true); }
    @EventHandler public void onPlace(BlockPlaceEvent event) { if (isPending(event.getPlayer())) event.setCancelled(true); }
    @EventHandler public void onDrop(PlayerDropItemEvent event) { if (isPending(event.getPlayer())) event.setCancelled(true); }
    @EventHandler public void onPickup(EntityPickupItemEvent event) { if (event.getEntity() instanceof Player player && isPending(player)) event.setCancelled(true); }
    @EventHandler public void onInventoryClick(InventoryClickEvent event) { if (event.getWhoClicked() instanceof Player player && isPending(player)) event.setCancelled(true); }
    @EventHandler public void onInventoryDrag(InventoryDragEvent event) { if (event.getWhoClicked() instanceof Player player && isPending(player)) event.setCancelled(true); }
    @EventHandler public void onSwap(PlayerSwapHandItemsEvent event) { if (isPending(event.getPlayer())) event.setCancelled(true); }
    @EventHandler public void onCommand(PlayerCommandPreprocessEvent event) { if (isPending(event.getPlayer())) event.setCancelled(true); }
    @SuppressWarnings("deprecation") @EventHandler public void onChat(AsyncPlayerChatEvent event) { if (isPending(event.getPlayer())) event.setCancelled(true); }
    @EventHandler public void onDamage(EntityDamageEvent event) { if (event.getEntity() instanceof Player player && isPending(player)) event.setCancelled(true); }
    @EventHandler public void onFood(FoodLevelChangeEvent event) { if (event.getEntity() instanceof Player player && isPending(player)) event.setCancelled(true); }

    @EventHandler
    public void onQuit(PlayerQuitEvent event) {
        PlayerState state = pending.remove(event.getPlayer().getUniqueId());
        if (state != null) {
            restore(event.getPlayer(), state);
        }
        event.setQuitMessage(null);
    }

    private record PlayerState(float walkSpeed, float flySpeed, boolean allowFlight,
                               boolean flying, boolean invulnerable, boolean collidable) { }
}
