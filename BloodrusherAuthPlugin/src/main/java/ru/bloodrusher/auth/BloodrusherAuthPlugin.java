package ru.bloodrusher.auth;

import org.bukkit.Bukkit;
import org.bukkit.ChatColor;
import org.bukkit.command.Command;
import org.bukkit.command.CommandSender;
import org.bukkit.command.TabExecutor;
import org.bukkit.entity.Player;
import org.bukkit.event.EventHandler;
import org.bukkit.event.Listener;
import org.bukkit.event.block.BlockBreakEvent;
import org.bukkit.event.block.BlockPlaceEvent;
import org.bukkit.event.entity.EntityDamageEvent;
import org.bukkit.event.entity.FoodLevelChangeEvent;
import org.bukkit.event.inventory.InventoryClickEvent;
import org.bukkit.event.inventory.InventoryDragEvent;
import org.bukkit.event.player.AsyncPlayerChatEvent;
import org.bukkit.event.player.PlayerDropItemEvent;
import org.bukkit.event.player.PlayerInteractEntityEvent;
import org.bukkit.event.player.PlayerInteractEvent;
import org.bukkit.event.player.PlayerJoinEvent;
import org.bukkit.event.player.PlayerMoveEvent;
import org.bukkit.event.player.PlayerPickupItemEvent;
import org.bukkit.event.player.PlayerCommandPreprocessEvent;
import org.bukkit.event.player.PlayerQuitEvent;
import org.bukkit.event.player.PlayerSwapHandItemsEvent;
import org.bukkit.plugin.messaging.PluginMessageListener;
import org.bukkit.plugin.java.JavaPlugin;

import java.nio.charset.StandardCharsets;
import java.security.MessageDigest;
import java.security.NoSuchAlgorithmException;
import java.security.SecureRandom;
import java.util.Base64;
import java.util.HexFormat;
import java.util.Locale;
import java.util.Map;
import java.util.UUID;
import java.util.concurrent.ConcurrentHashMap;

public final class BloodrusherAuthPlugin extends JavaPlugin
        implements Listener, PluginMessageListener, TabExecutor {

    public static final String CHANNEL = "bloodrusher:auth";
    private static final String TOKEN_PREFIX = "BR1:";
    private static final SecureRandom RANDOM = new SecureRandom();

    private final Map<String, IssuedToken> issuedTokens = new ConcurrentHashMap<>();
    private final Map<UUID, PendingPlayer> pendingPlayers = new ConcurrentHashMap<>();

    @Override
    public void onEnable() {
        saveDefaultConfig();
        getServer().getPluginManager().registerEvents(this, this);
        getServer().getMessenger().registerIncomingPluginChannel(this, CHANNEL, this);

        if (getCommand("brauth") != null) {
            getCommand("brauth").setExecutor(this);
            getCommand("brauth").setTabCompleter(this);
        }

        getLogger().info("BloodrusherAuth enabled. Waiting for launcher tokens on " + CHANNEL);
        getLogger().warning("Prototype mode: tokens are issued manually with /brauth issue <nickname>.");
        getLogger().warning("Do not treat this prototype as production-grade account security yet.");
    }

    @Override
    public void onDisable() {
        for (Player player : Bukkit.getOnlinePlayers()) {
            PendingPlayer pending = pendingPlayers.get(player.getUniqueId());
            if (pending != null) {
                restorePlayer(player, pending);
            }
        }
        pendingPlayers.clear();
        issuedTokens.clear();
        getServer().getMessenger().unregisterIncomingPluginChannel(this, CHANNEL, this);
    }

    @Override
    public void onPluginMessageReceived(String channel, Player player, byte[] message) {
        if (!CHANNEL.equals(channel) || player == null) {
            return;
        }

        // Do not parse arbitrarily large client payloads.
        if (message == null || message.length < 5 || message.length > 256) {
            reject(player, "Некорректный пакет авторизации.");
            return;
        }

        String payload = new String(message, StandardCharsets.UTF_8);
        if (!payload.startsWith(TOKEN_PREFIX)) {
            reject(player, "Неподдерживаемая версия протокола авторизации.");
            return;
        }

        String token = payload.substring(TOKEN_PREFIX.length()).trim();
        if (token.isEmpty() || token.length() > 128) {
            reject(player, "Пустой или некорректный токен.");
            return;
        }

        // Run all player state changes on the server thread.
        Bukkit.getScheduler().runTask(this, () -> validateToken(player, token));
    }

    private void validateToken(Player player, String token) {
        if (!player.isOnline()) {
            return;
        }

        PendingPlayer pending = pendingPlayers.get(player.getUniqueId());
        if (pending == null) {
            // The player is already authenticated or is no longer in the gate.
            return;
        }

        String tokenHash = sha256(token);
        IssuedToken issued = issuedTokens.remove(tokenHash); // one-time use, even on a failed attempt

        if (issued == null
                || issued.expiresAtMillis() < System.currentTimeMillis()
                || !issued.nickname().equalsIgnoreCase(player.getName())) {
            reject(player, color(getConfig().getString("messages.invalid-token",
                    "&cНе удалось подтвердить вход через Bloodrusher Launcher.")));
            return;
        }

        pendingPlayers.remove(player.getUniqueId());
        restorePlayer(player, pending);
        revealPlayer(player);

        player.sendMessage(color(getConfig().getString("messages.success",
                "&aАвторизация Bloodrusher пройдена. Добро пожаловать!")));
        Bukkit.broadcastMessage(ChatColor.GREEN + "[Bloodrusher] " + ChatColor.WHITE
                + player.getName() + ChatColor.GRAY + " прошёл авторизацию.");
        getLogger().info("Authenticated " + player.getName() + " with a one-time launcher token.");
    }

    private void reject(Player player, String reason) {
        Bukkit.getScheduler().runTask(this, () -> {
            if (player.isOnline()) {
                player.kickPlayer(color(reason));
            }
        });
    }

    @EventHandler
    public void onJoin(PlayerJoinEvent event) {
        Player player = event.getPlayer();
        event.setJoinMessage(null);

        if (getConfig().getBoolean("allow-operators-to-bypass", false) && player.isOp()) {
            player.sendMessage(ChatColor.YELLOW + "[Bloodrusher] Operator bypass is enabled.");
            return;
        }

        PendingPlayer state = new PendingPlayer(
                player.getWalkSpeed(),
                player.getFlySpeed(),
                player.getAllowFlight(),
                player.isFlying(),
                player.isInvulnerable(),
                player.isCollidable()
        );
        pendingPlayers.put(player.getUniqueId(), state);

        // Keep unauthenticated players isolated and unable to interact with the world.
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

        player.sendMessage(color(getConfig().getString("messages.waiting",
                "&eПроверка Bloodrusher Launcher...")));

        int timeout = Math.max(3, getConfig().getInt("auth-timeout-seconds", 8));
        Bukkit.getScheduler().runTaskLater(this, () -> {
            PendingPlayer stillPending = pendingPlayers.remove(player.getUniqueId());
            if (stillPending != null && player.isOnline()) {
                player.kickPlayer(color(getConfig().getString("messages.timeout",
                        "&cДля входа на сервер запустите игру через Bloodrusher Launcher.")));
            }
        }, timeout * 20L);
    }

    private void revealPlayer(Player player) {
        for (Player other : Bukkit.getOnlinePlayers()) {
            if (other.equals(player)) {
                continue;
            }
            other.showPlayer(this, player);
            player.showPlayer(this, other);
        }
    }

    private void restorePlayer(Player player, PendingPlayer state) {
        player.setWalkSpeed(state.walkSpeed());
        player.setFlySpeed(state.flySpeed());
        player.setInvulnerable(state.invulnerable());
        player.setCollidable(state.collidable());
        player.setAllowFlight(state.allowFlight());
        if (state.allowFlight()) {
            player.setFlying(state.flying());
        }
    }

    @EventHandler
    public void onMove(PlayerMoveEvent event) {
        if (isPending(event.getPlayer())) {
            event.setCancelled(true);
        }
    }

    @EventHandler
    public void onInteract(PlayerInteractEvent event) {
        if (isPending(event.getPlayer())) {
            event.setCancelled(true);
        }
    }

    @EventHandler
    public void onInteractEntity(PlayerInteractEntityEvent event) {
        if (isPending(event.getPlayer())) {
            event.setCancelled(true);
        }
    }

    @EventHandler
    public void onBreak(BlockBreakEvent event) {
        if (isPending(event.getPlayer())) {
            event.setCancelled(true);
        }
    }

    @EventHandler
    public void onPlace(BlockPlaceEvent event) {
        if (isPending(event.getPlayer())) {
            event.setCancelled(true);
        }
    }

    @EventHandler
    public void onDrop(PlayerDropItemEvent event) {
        if (isPending(event.getPlayer())) {
            event.setCancelled(true);
        }
    }

    @SuppressWarnings("deprecation")
    @EventHandler
    public void onPickup(PlayerPickupItemEvent event) {
        if (isPending(event.getPlayer())) {
            event.setCancelled(true);
        }
    }

    @EventHandler
    public void onInventoryClick(InventoryClickEvent event) {
        if (event.getWhoClicked() instanceof Player player && isPending(player)) {
            event.setCancelled(true);
        }
    }

    @EventHandler
    public void onInventoryDrag(InventoryDragEvent event) {
        if (event.getWhoClicked() instanceof Player player && isPending(player)) {
            event.setCancelled(true);
        }
    }

    @EventHandler
    public void onSwapHands(PlayerSwapHandItemsEvent event) {
        if (isPending(event.getPlayer())) {
            event.setCancelled(true);
        }
    }

    @EventHandler
    public void onCommand(PlayerCommandPreprocessEvent event) {
        if (isPending(event.getPlayer())) {
            event.setCancelled(true);
        }
    }

    @SuppressWarnings("deprecation")
    @EventHandler
    public void onChat(AsyncPlayerChatEvent event) {
        if (isPending(event.getPlayer())) {
            event.setCancelled(true);
        }
    }

    @EventHandler
    public void onDamage(EntityDamageEvent event) {
        if (event.getEntity() instanceof Player player && isPending(player)) {
            event.setCancelled(true);
        }
    }

    @EventHandler
    public void onFoodChange(FoodLevelChangeEvent event) {
        if (event.getEntity() instanceof Player player && isPending(player)) {
            event.setCancelled(true);
        }
    }

    @EventHandler
    public void onQuit(PlayerQuitEvent event) {
        PendingPlayer pending = pendingPlayers.remove(event.getPlayer().getUniqueId());
        if (pending != null) {
            restorePlayer(event.getPlayer(), pending);
        }
        event.setQuitMessage(null);
    }

    private boolean isPending(Player player) {
        return pendingPlayers.containsKey(player.getUniqueId());
    }

    private String createToken() {
        byte[] bytes = new byte[32];
        RANDOM.nextBytes(bytes);
        return Base64.getUrlEncoder().withoutPadding().encodeToString(bytes);
    }

    private String sha256(String value) {
        try {
            byte[] digest = MessageDigest.getInstance("SHA-256")
                    .digest(value.getBytes(StandardCharsets.UTF_8));
            return HexFormat.of().formatHex(digest);
        } catch (NoSuchAlgorithmException exception) {
            throw new IllegalStateException("SHA-256 is unavailable", exception);
        }
    }

    private String color(String input) {
        return ChatColor.translateAlternateColorCodes('&', input == null ? "" : input);
    }

    @Override
    public boolean onCommand(CommandSender sender, Command command, String label, String[] args) {
        if (!sender.hasPermission("bloodrusherauth.admin")) {
            sender.sendMessage(ChatColor.RED + "Недостаточно прав.");
            return true;
        }

        if (args.length == 0) {
            sender.sendMessage(ChatColor.GOLD + "BloodrusherAuth commands:");
            sender.sendMessage(ChatColor.YELLOW + "/brauth issue <nickname> [seconds]");
            sender.sendMessage(ChatColor.YELLOW + "/brauth revoke <token>");
            sender.sendMessage(ChatColor.YELLOW + "/brauth status");
            sender.sendMessage(ChatColor.YELLOW + "/brauth reload");
            return true;
        }

        switch (args[0].toLowerCase(Locale.ROOT)) {
            case "issue" -> {
                if (args.length < 2 || !args[1].matches("[A-Za-z0-9_]{3,16}")) {
                    sender.sendMessage(ChatColor.RED + "Использование: /brauth issue <nickname> [seconds]");
                    return true;
                }

                int defaultTtl = Math.max(15, getConfig().getInt("token-ttl-seconds", 120));
                int maxTtl = Math.max(defaultTtl, getConfig().getInt("max-token-ttl-seconds", 600));
                int ttl = defaultTtl;
                if (args.length >= 3) {
                    try {
                        ttl = Integer.parseInt(args[2]);
                    } catch (NumberFormatException exception) {
                        sender.sendMessage(ChatColor.RED + "Время жизни должно быть числом секунд.");
                        return true;
                    }
                }
                if (ttl < 15 || ttl > maxTtl) {
                    sender.sendMessage(ChatColor.RED + "Допустимый срок: от 15 до " + maxTtl + " секунд.");
                    return true;
                }

                String token = createToken();
                issuedTokens.put(sha256(token), new IssuedToken(
                        args[1],
                        System.currentTimeMillis() + ttl * 1000L
                ));

                sender.sendMessage(ChatColor.GREEN + "Одноразовый токен создан для " + args[1] + ".");
                sender.sendMessage(ChatColor.YELLOW + "Срок действия: " + ttl + " сек.");
                sender.sendMessage(ChatColor.GOLD + "TOKEN: " + ChatColor.WHITE + token);
                sender.sendMessage(ChatColor.GRAY + "Передайте токен клиентскому Bloodrusher-моду. Не публикуйте его.");
                getLogger().info("Issued one-time token for " + args[1] + " (expires in " + ttl + " seconds).");
                return true;
            }
            case "revoke" -> {
                if (args.length != 2) {
                    sender.sendMessage(ChatColor.RED + "Использование: /brauth revoke <token>");
                    return true;
                }
                boolean removed = issuedTokens.remove(sha256(args[1])) != null;
                sender.sendMessage(removed
                        ? ChatColor.GREEN + "Токен отозван."
                        : ChatColor.RED + "Активный токен не найден.");
                return true;
            }
            case "status" -> {
                sender.sendMessage(ChatColor.GOLD + "Ожидают авторизации: " + pendingPlayers.size());
                sender.sendMessage(ChatColor.GOLD + "Активные одноразовые токены: " + issuedTokens.size());
                return true;
            }
            case "reload" -> {
                reloadConfig();
                sender.sendMessage(ChatColor.GREEN + "Конфигурация BloodrusherAuth перезагружена.");
                return true;
            }
            default -> {
                sender.sendMessage(ChatColor.RED + "Неизвестная команда. Используйте /brauth.");
                return true;
            }
        }
    }

    @Override
    public java.util.List<String> onTabComplete(
            CommandSender sender, Command command, String alias, String[] args) {
        if (!sender.hasPermission("bloodrusherauth.admin")) {
            return java.util.Collections.emptyList();
        }
        if (args.length == 1) {
            return java.util.List.of("issue", "revoke", "status", "reload").stream()
                    .filter(value -> value.startsWith(args[0].toLowerCase(Locale.ROOT)))
                    .toList();
        }
        return java.util.Collections.emptyList();
    }

    private record IssuedToken(String nickname, long expiresAtMillis) { }

    private record PendingPlayer(
            float walkSpeed,
            float flySpeed,
            boolean allowFlight,
            boolean flying,
            boolean invulnerable,
            boolean collidable
    ) { }
}